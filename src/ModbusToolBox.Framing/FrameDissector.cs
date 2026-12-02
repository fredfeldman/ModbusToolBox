using System.Globalization;
using System.Text;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Framing;

/// <summary>One field of a dissected frame. Offset and length count bytes of the input (characters for ASCII frames).</summary>
public sealed record FrameField(int Offset, int Length, string Name, string Value, string? SpecRef = null, bool IsError = false)
{
    public string Raw { get; init; } = "";
}

/// <summary>Result of <see cref="FrameDissector.Dissect"/>.</summary>
public sealed record FrameDissection(
    FrameFormat Format,
    FrameDirection Direction,
    byte[] Bytes,
    IReadOnlyList<FrameField> Fields,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings)
{
    public byte? UnitId { get; init; }
    public byte[]? Pdu { get; init; }
    public ModbusRequest? Request { get; init; }
    public ModbusResponse? Response { get; init; }
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// Field-by-field breakdown of an RTU, ASCII or MBAP frame (or a bare PDU) for the frame decoder:
/// checksums verified, every field named with its value and the spec section that defines it.
/// Never throws on bad input; problems are reported as errors on the result.
/// </summary>
public static class FrameDissector
{
    /// <summary>
    /// Turns pasted text into bytes: an ASCII frame (":0103...\r\n", taken literally), or hex in any common
    /// layout ("01 03 00 6B", "0x01,0x03", "01036B"). Throws <see cref="FormatException"/>.
    /// </summary>
    public static byte[] ParseInput(string text)
    {
        var t = text.Trim();
        if (t.StartsWith(':'))
        {
            // Allow the escaped forms people copy from logs.
            var literal = t.Replace("\\r", "\r").Replace("\\n", "\n").Replace("<CR>", "\r").Replace("<LF>", "\n");
            if (!literal.EndsWith('\n')) literal = literal.TrimEnd('\r') + "\r\n";
            return Encoding.ASCII.GetBytes(literal);
        }
        var cleaned = new StringBuilder();
        foreach (var token in t.Split([' ', ',', ';', '\t', '\r', '\n', '-', ':'], StringSplitOptions.RemoveEmptyEntries))
        {
            var tok = token.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? token[2..] : token;
            if (tok.Length % 2 == 1) tok = "0" + tok;
            cleaned.Append(tok);
        }
        if (cleaned.Length == 0) throw new FormatException("No bytes given.");
        try
        {
            return Convert.FromHexString(cleaned.ToString());
        }
        catch (FormatException)
        {
            throw new FormatException("Input isn't hex bytes or an ASCII frame starting with ':'.");
        }
    }

    /// <summary>Guesses the framing: ':' start is ASCII; a consistent MBAP header is TCP; otherwise RTU.</summary>
    public static FrameFormat DetectFormat(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > 0 && bytes[0] == AsciiAdu.Start) return FrameFormat.Ascii;
        if (bytes.Length >= MbapHeader.Size + 1 && bytes[2] == 0 && bytes[3] == 0 && ((bytes[4] << 8) | bytes[5]) == bytes.Length - 6)
            return FrameFormat.Tcp;
        return FrameFormat.Rtu;
    }

    public static FrameDissection Dissect(byte[] bytes, FrameFormat? format = null, FrameDirection direction = FrameDirection.Unknown)
    {
        var f = format ?? DetectFormat(bytes);
        var b = new Builder(bytes);
        byte? unit = null;
        byte[]? pdu = null;
        Func<int, int> map = i => i;
        var pduOffset = 0;

        switch (f)
        {
            case FrameFormat.Rtu:
            {
                if (bytes.Length < 4) b.Error($"An RTU frame is at least 4 bytes (address, function, CRC); got {bytes.Length}.");
                if (bytes.Length > ModbusLimits.MaxRtuAduLength) b.Error($"RTU frame is {bytes.Length} bytes; the maximum is {ModbusLimits.MaxRtuAduLength} [MB-SL].");
                if (bytes.Length < 2) break;
                unit = bytes[0];
                b.Add(0, 1, "Slave address", DescribeAddress(bytes[0]), "[MB-SL] addressing", bytes[0] > ModbusLimits.MaxUnicastAddress);
                if (bytes[0] > ModbusLimits.MaxUnicastAddress) b.Warn($"Address {bytes[0]} is reserved (248–255) [MB-SL].");
                if (bytes.Length >= 4)
                {
                    pdu = bytes[1..^2];
                    pduOffset = 1;
                    var crc = Crc16.Compute(bytes.AsSpan(0, bytes.Length - 2));
                    var ok = Crc16.IsValid(bytes);
                    b.Add(bytes.Length - 2, 2, "CRC", ok
                        ? $"0x{crc:X4} OK (sent low byte first)"
                        : $"wrong: frame has {bytes[^2]:X2} {bytes[^1]:X2}, expected {(byte)crc:X2} {(byte)(crc >> 8):X2}",
                        "[MB-SL] CRC-16", !ok);
                    if (!ok) b.Error("CRC mismatch; a slave must ignore this frame [MB-SL].");
                }
                else pdu = bytes[1..];
                break;
            }
            case FrameFormat.Ascii:
            {
                b.Add(0, 1, "Start", "':'", "[MB-SL] ASCII framing");
                var cr = Array.IndexOf(bytes, AsciiAdu.CarriageReturn);
                var end = cr < 0 ? bytes.Length : cr;
                var hex = bytes.AsSpan(1, Math.Max(0, end - 1));
                var lowercase = false;
                var binary = new List<byte>();
                for (var i = 0; i + 1 < hex.Length; i += 2)
                {
                    if (!byte.TryParse(Encoding.ASCII.GetString(hex.Slice(i, 2)), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
                    {
                        b.Error($"Non-hex characters at position {1 + i}.");
                        break;
                    }
                    if (hex.Slice(i, 2).ToArray().Any(c => c is >= (byte)'a' and <= (byte)'f')) lowercase = true;
                    binary.Add(v);
                }
                if (hex.Length % 2 == 1) b.Error("Odd number of hex characters.");
                if (lowercase) b.Warn("Lowercase hex digits; [MB-SL] specifies uppercase.");
                map = i => 1 + 2 * i;
                if (binary.Count >= 1)
                {
                    unit = binary[0];
                    b.Add(1, 2, "Slave address", DescribeAddress(binary[0]), "[MB-SL] addressing");
                }
                if (binary.Count >= 3)
                {
                    pdu = [.. binary.Skip(1).Take(binary.Count - 2)];
                    pduOffset = 1;
                    var lrc = Lrc.Compute(binary.Take(binary.Count - 1).ToArray());
                    var ok = lrc == binary[^1];
                    b.Add(map(binary.Count - 1), 2, "LRC", ok ? $"0x{lrc:X2} OK" : $"wrong: frame has {binary[^1]:X2}, expected {lrc:X2}", "[MB-SL] LRC", !ok);
                    if (!ok) b.Error("LRC mismatch; a slave must ignore this frame [MB-SL].");
                }
                else b.Error("An ASCII frame needs at least address, function and LRC.");
                if (cr < 0) b.Error("No CR LF at the end of the frame.");
                else
                {
                    var lf = cr + 1 < bytes.Length ? bytes[cr + 1] : (byte?)null;
                    b.Add(cr, lf is null ? 1 : 2, "End", lf == AsciiAdu.DefaultLineFeed ? "CR LF" : lf is null ? "CR (LF missing)" : $"CR + 0x{lf:X2} (changed delimiter, FC 08/03)", "[MB-SL] ASCII framing", lf is null);
                    if (lf is null) b.Error("LF missing after CR.");
                    if (cr + 2 < bytes.Length) b.Error($"{bytes.Length - cr - 2} extra character(s) after the end of the frame.");
                }
                if (bytes.Length > ModbusLimits.MaxAsciiFrameChars) b.Error($"ASCII frame is {bytes.Length} characters; the maximum is {ModbusLimits.MaxAsciiFrameChars}.");
                break;
            }
            default:
            {
                if (bytes.Length < MbapHeader.Size + 1)
                {
                    b.Error($"An MBAP frame is at least 8 bytes; got {bytes.Length}.");
                    break;
                }
                var h = MbapHeader.Read(bytes);
                unit = h.UnitId;
                b.Add(0, 2, "Transaction ID", h.TransactionId.ToString(CultureInfo.InvariantCulture), "[MB-TCP] MBAP header");
                b.Add(2, 2, "Protocol ID", h.ProtocolId == 0 ? "0 (Modbus)" : $"{h.ProtocolId} (not Modbus)", "[MB-TCP] MBAP header", h.ProtocolId != 0);
                if (h.ProtocolId != 0) b.Error("Protocol ID must be 0 for Modbus [MB-TCP].");
                var lengthOk = h.Length == bytes.Length - 6;
                b.Add(4, 2, "Length", lengthOk ? $"{h.Length} (unit ID + PDU)" : $"{h.Length}, but {bytes.Length - 6} bytes follow", "[MB-TCP] MBAP header", !lengthOk);
                if (!lengthOk) b.Error($"MBAP length says {h.Length} bytes follow; {bytes.Length - 6} do.");
                b.Add(6, 1, "Unit ID", h.UnitId == MbapHeader.DirectUnitId ? "255 (0xFF: the device itself)" : h.UnitId.ToString(CultureInfo.InvariantCulture), "[MB-TCP] MBAP header");
                pdu = bytes[MbapHeader.Size..];
                pduOffset = MbapHeader.Size;
                break;
            }
        }

        var dir = direction;
        ModbusRequest? request = null;
        ModbusResponse? response = null;
        if (pdu is { Length: > 0 })
        {
            if (pdu.Length > ModbusLimits.MaxPduLength) b.Error($"PDU is {pdu.Length} bytes; the maximum is {ModbusLimits.MaxPduLength} [MB-AP] §4.1.");
            if (dir == FrameDirection.Unknown)
            {
                dir = DirectionClassifier.Classify(pdu, FrameDirection.Unknown, out var ambiguous);
                if (ambiguous) b.Warn("The PDU is valid as both a request and a response (FC 05/06/15/16/22 echoes); shown as a request.");
                if (dir == FrameDirection.Unknown) dir = (pdu[0] & FunctionCodeInfo.ExceptionFlag) != 0 ? FrameDirection.Response : FrameDirection.Request;
            }
            DissectPdu(b, pdu, i => map(pduOffset + i), dir);
            try
            {
                if (dir == FrameDirection.Response) response = ModbusPdu.DecodeResponse(pdu);
                else
                {
                    request = ModbusPdu.DecodeRequest(pdu);
                    if (request.Validate() is { } v) b.Warn($"A server would answer exception {(byte)v.Code:X2}: {v.Message}");
                }
            }
            catch (ModbusFormatException ex)
            {
                b.Error(ex.Message);
            }
        }
        else if (b.Errors.Count == 0) b.Error("No PDU.");

        // Header and checksum fields are added before the PDU is walked; list everything in wire order.
        return new FrameDissection(f, dir, bytes, [.. b.Fields.OrderBy(x => x.Offset)], b.Errors, b.Warnings)
        {
            UnitId = unit,
            Pdu = pdu,
            Request = request,
            Response = response,
        };
    }

    private static string DescribeAddress(byte a) => a switch
    {
        0 => "0 (broadcast)",
        > ModbusLimits.MaxUnicastAddress => $"{a} (reserved)",
        _ => a.ToString(CultureInfo.InvariantCulture),
    };

    private static string Section(byte fc) => (fc & 0x7F) switch
    {
        0x01 => "[MB-AP] §6.1", 0x02 => "[MB-AP] §6.2", 0x03 => "[MB-AP] §6.3", 0x04 => "[MB-AP] §6.4",
        0x05 => "[MB-AP] §6.5", 0x06 => "[MB-AP] §6.6", 0x07 => "[MB-AP] §6.7", 0x08 => "[MB-AP] §6.8",
        0x0B => "[MB-AP] §6.9", 0x0C => "[MB-AP] §6.10", 0x0F => "[MB-AP] §6.11", 0x10 => "[MB-AP] §6.12",
        0x11 => "[MB-AP] §6.13", 0x14 => "[MB-AP] §6.14", 0x15 => "[MB-AP] §6.15", 0x16 => "[MB-AP] §6.16",
        0x17 => "[MB-AP] §6.17", 0x18 => "[MB-AP] §6.18", 0x2B => "[MB-AP] §6.19",
        _ => "[MB-AP] §5",
    };

    private static void DissectPdu(Builder b, byte[] pdu, Func<int, int> map, FrameDirection dir)
    {
        var c = new Cursor(b, pdu, map);
        var fc = pdu[0];
        var spec = Section(fc);
        var isException = (fc & FunctionCodeInfo.ExceptionFlag) != 0;
        c.Field("Function code", 1, s => $"0x{s[0]:X2} {FunctionCodeInfo.Describe(s[0])}", spec);

        if (isException)
        {
            c.Field("Exception code", 1, s => $"0x{s[0]:X2} {(Enum.IsDefined((ExceptionCode)s[0]) ? ((ExceptionCode)s[0]).ToString() : "non-standard")}", "[MB-AP] §7");
            c.Rest("Extra bytes", spec, error: true);
            return;
        }

        var request = dir != FrameDirection.Response;
        switch (fc)
        {
            case 0x01 or 0x02 or 0x03 or 0x04 when request:
                c.U16("Starting address", spec);
                c.U16("Quantity", spec);
                break;
            case 0x01 or 0x02:
            {
                var n = c.Byte("Byte count", spec);
                c.Field("Bit values", n, s => string.Join(" ", s.ToArray().Select(x => Convert.ToString(x, 2).PadLeft(8, '0'))) + " (LSB = first)", spec);
                break;
            }
            case 0x03 or 0x04 or 0x17 when !request:
            {
                var n = c.Byte("Byte count", spec);
                c.Registers("Register values", n, spec);
                break;
            }
            case 0x05:
                c.U16("Output address", spec);
                c.Field("Output value", 2, s => (s[0] << 8 | s[1]) switch
                {
                    0xFF00 => "0xFF00 (ON)",
                    0x0000 => "0x0000 (OFF)",
                    var v => $"0x{v:X4} (invalid: must be FF00 or 0000)",
                }, spec, s => (s[0] << 8 | s[1]) is not (0xFF00 or 0));
                break;
            case 0x06:
                c.U16("Register address", spec);
                c.U16("Register value", spec, hex: true);
                break;
            case 0x07 when !request:
                c.Field("Output data", 1, s => Convert.ToString(s[0], 2).PadLeft(8, '0'), spec);
                break;
            case 0x08:
                c.Field("Sub-function", 2, s => (DiagnosticSubFunction)(s[0] << 8 | s[1]) is var sf && Enum.IsDefined(sf)
                    ? $"0x{(ushort)sf:X4} {sf}" : $"0x{s[0] << 8 | s[1]:X4} (unknown)", spec);
                c.Rest("Data", spec);
                break;
            case 0x0B when !request:
                c.U16("Status", spec, hex: true);
                c.U16("Event count", spec);
                break;
            case 0x0C when !request:
            {
                var n = c.Byte("Byte count", spec);
                c.U16("Status", spec, hex: true);
                c.U16("Event count", spec);
                c.U16("Message count", spec);
                c.Field("Events (newest first)", Math.Max(0, n - 6), s => Convert.ToHexString(s), spec);
                break;
            }
            case 0x0F or 0x10 when request:
            {
                c.U16("Starting address", spec);
                c.U16("Quantity", spec);
                var n = c.Byte("Byte count", spec);
                if (fc == 0x10) c.Registers("Register values", n, spec);
                else c.Field("Output values", n, s => string.Join(" ", s.ToArray().Select(x => Convert.ToString(x, 2).PadLeft(8, '0'))) + " (LSB = first)", spec);
                break;
            }
            case 0x0F or 0x10:
                c.U16("Starting address", spec);
                c.U16("Quantity", spec);
                break;
            case 0x11 when !request:
            {
                var n = c.Byte("Byte count", spec);
                c.Field("Server ID, run indicator, additional data", n, s => $"{Convert.ToHexString(s)} \"{Printable(s)}\"", spec);
                break;
            }
            case 0x14 when request:
            {
                var n = c.Byte("Byte count", spec);
                for (var i = 0; i < n / 7 && c.Remaining > 0; i++)
                {
                    c.Byte($"Sub-request {i + 1}: reference type", spec);
                    c.U16($"Sub-request {i + 1}: file number", spec);
                    c.U16($"Sub-request {i + 1}: record number", spec);
                    c.U16($"Sub-request {i + 1}: record length", spec);
                }
                break;
            }
            case 0x14:
            {
                c.Byte("Response data length", spec);
                for (var i = 1; c.Remaining > 0; i++)
                {
                    var len = c.Byte($"Sub-response {i}: file response length", spec);
                    c.Byte($"Sub-response {i}: reference type", spec);
                    c.Registers($"Sub-response {i}: record data", Math.Max(0, len - 1), spec);
                }
                break;
            }
            case 0x15:
            {
                c.Byte("Request data length", spec);
                for (var i = 1; c.Remaining > 0; i++)
                {
                    c.Byte($"Sub-request {i}: reference type", spec);
                    c.U16($"Sub-request {i}: file number", spec);
                    c.U16($"Sub-request {i}: record number", spec);
                    var len = c.U16($"Sub-request {i}: record length", spec);
                    c.Registers($"Sub-request {i}: record data", len * 2, spec);
                }
                break;
            }
            case 0x16:
                c.U16("Reference address", spec);
                c.U16("AND mask", spec, hex: true);
                c.U16("OR mask", spec, hex: true);
                break;
            case 0x17:
            {
                c.U16("Read starting address", spec);
                c.U16("Quantity to read", spec);
                c.U16("Write starting address", spec);
                c.U16("Quantity to write", spec);
                var n = c.Byte("Write byte count", spec);
                c.Registers("Write register values", n, spec);
                break;
            }
            case 0x18 when request:
                c.U16("FIFO pointer address", spec);
                break;
            case 0x18:
            {
                c.U16("Byte count", spec);
                var n = c.U16("FIFO count", spec);
                c.Registers("FIFO values", n * 2, spec);
                break;
            }
            case 0x2B:
            {
                var mei = c.Byte("MEI type", spec, v => v switch { 0x0E => "14 Read Device Identification", 0x0D => "13 CANopen General Reference", _ => v.ToString(CultureInfo.InvariantCulture) });
                if (mei != MeiType.ReadDeviceIdentification) { c.Rest("MEI data", spec); break; }
                const string idSpec = "[MB-AP] §6.21";
                c.Byte("Read device ID code", idSpec, v => v switch { 1 => "1 basic", 2 => "2 regular", 3 => "3 extended", 4 => "4 individual", _ => $"{v} (invalid)" });
                if (request)
                {
                    c.Byte("Object ID", idSpec, v => $"0x{v:X2}");
                    break;
                }
                c.Byte("Conformity level", idSpec, v => $"0x{v:X2}");
                c.Byte("More follows", idSpec, v => v == 0xFF ? "0xFF yes" : v == 0 ? "0x00 no" : $"0x{v:X2} (invalid)");
                c.Byte("Next object ID", idSpec, v => $"0x{v:X2}");
                var count = c.Byte("Number of objects", idSpec);
                for (var i = 0; i < count && c.Remaining > 0; i++)
                {
                    var id = c.Byte($"Object {i + 1}: ID", idSpec, v => v <= 6 ? $"0x{v:X2} {(DeviceIdObject)v}" : $"0x{v:X2}");
                    var len = c.Byte($"Object {i + 1}: length", idSpec);
                    c.Field($"Object {i + 1}: value", len, s => $"\"{Printable(s)}\"", idSpec);
                    _ = id;
                }
                break;
            }
            default:
                break;
        }
        var known = FunctionCodeInfo.IsPublic(fc);
        c.Rest(known ? "Unexpected extra bytes" : "Data", spec, error: known);
    }

    private static string Printable(ReadOnlySpan<byte> s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s) sb.Append(ch is >= 0x20 and < 0x7F ? (char)ch : '.');
        return sb.ToString();
    }

    private sealed class Builder(byte[] bytes)
    {
        public readonly List<FrameField> Fields = [];
        public readonly List<string> Errors = [];
        public readonly List<string> Warnings = [];

        public void Add(int offset, int length, string name, string value, string? spec = null, bool error = false)
        {
            var raw = offset + length <= bytes.Length ? Convert.ToHexString(bytes, offset, length) : "";
            Fields.Add(new FrameField(offset, length, name, value, spec, error) { Raw = raw });
        }

        public void Error(string message) => Errors.Add(message);
        public void Warn(string message) => Warnings.Add(message);
    }

    /// <summary>Walks the PDU, adding a field per element; reports truncation once.</summary>
    private sealed class Cursor(Builder b, byte[] pdu, Func<int, int> map)
    {
        private int _pos;
        private bool _truncated;
        public int Remaining => pdu.Length - _pos;

        public bool Field(string name, int length, Func<ReadOnlySpan<byte>, string> format, string spec, Func<ReadOnlySpan<byte>, bool>? isError = null)
        {
            if (length <= 0) return true;
            if (Remaining < length)
            {
                if (!_truncated && Remaining > 0)
                    b.Add(map(_pos), Span(Remaining), name, $"truncated: {Remaining} of {length} bytes", spec, true);
                Truncate(name);
                _pos = pdu.Length;
                return false;
            }
            var slice = pdu.AsSpan(_pos, length);
            b.Add(map(_pos), Span(length), name, format(slice), spec, isError?.Invoke(slice) ?? false);
            _pos += length;
            return true;
        }

        public int Byte(string name, string spec, Func<byte, string>? format = null)
        {
            var v = -1;
            Field(name, 1, s => { v = s[0]; return format?.Invoke(s[0]) ?? s[0].ToString(CultureInfo.InvariantCulture); }, spec);
            return Math.Max(v, 0);
        }

        public int U16(string name, string spec, bool hex = false)
        {
            var v = -1;
            Field(name, 2, s =>
            {
                v = s[0] << 8 | s[1];
                return hex ? $"0x{v:X4}" : $"{v} (0x{v:X4})";
            }, spec);
            return Math.Max(v, 0);
        }

        public void Registers(string name, int byteCount, string spec) =>
            Field(name, byteCount, s =>
            {
                var regs = new List<string>();
                for (var i = 0; i + 1 < s.Length; i += 2) regs.Add($"{s[i] << 8 | s[i + 1]:X4}");
                return string.Join(" ", regs) + (s.Length % 2 == 1 ? " (odd byte count)" : "");
            }, spec, s => s.Length % 2 == 1);

        public void Rest(string name, string spec, bool error = false)
        {
            if (Remaining <= 0) return;
            b.Add(map(_pos), Span(Remaining), name, Convert.ToHexString(pdu, _pos, Remaining), spec, error);
            if (error) b.Error($"{Remaining} unexpected byte(s) at the end of the PDU.");
            _pos = pdu.Length;
        }

        private void Truncate(string name)
        {
            if (_truncated) return;
            _truncated = true;
            b.Error($"PDU ends inside '{name}'.");
        }

        // Converts a PDU byte count into input units (2 characters per byte for ASCII).
        private int Span(int byteCount) => map(_pos + byteCount) - map(_pos);
    }
}
