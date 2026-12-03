using System.CommandLine;
using System.Globalization;
using System.IO.Ports;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ModbusToolBox.Engine;
using ModbusToolBox.Framing;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Cli;

/// <summary>Raised for bad command-line input; reported without a stack trace, exit code 3.</summary>
public sealed class UsageException(string message) : Exception(message);

/// <summary>Connection options shared by every command that talks to a device.</summary>
internal sealed class ConnectionOptions
{
    public readonly Option<string?> Tcp = new("--tcp") { Description = "Connect over TCP: host[:port] (port 502 if omitted)." };
    public readonly Option<string?> Udp = new("--udp") { Description = "Connect over UDP: host[:port] (port 502 if omitted)." };
    public readonly Option<string?> Tls = new("--tls") { Description = "Connect with Modbus/TCP Security [MB-SEC]: host[:port] (port 802 if omitted). Needs --cert, and --ca unless the server's CA is trusted by Windows." };
    public readonly TlsOptions TlsOpts = new();
    public readonly Option<string?> Serial = new("--serial", "-s") { Description = "Serial port, e.g. COM3." };
    public readonly Option<string?> FramingOpt = new("--framing") { Description = "rtu, ascii or tcp (MBAP). Default: rtu on serial, tcp on TCP/UDP. Use rtu on TCP for RTU-over-TCP converters." };
    public readonly Option<int> Baud = new("--baud", "-b") { Description = "Serial baud rate.", DefaultValueFactory = _ => 19200 };
    public readonly Option<string> ParityOpt = new("--parity") { Description = "none, even or odd. [MB-SL] default is even.", DefaultValueFactory = _ => "even" };
    public readonly Option<int?> DataBits = new("--data-bits") { Description = "Data bits. Default 8 (RTU) or 7 (ASCII)." };
    public readonly Option<int?> StopBits = new("--stop-bits") { Description = "1 or 2. Default 1, or 2 when parity is none ([MB-SL])." };
    public readonly Option<string> Unit = new("--unit", "-u") { Description = "Slave address / Unit ID (0 = serial broadcast).", DefaultValueFactory = _ => "1" };
    public readonly Option<int> Timeout = new("--timeout") { Description = "Response timeout in ms.", DefaultValueFactory = _ => 1000 };
    public readonly Option<int> Retries = new("--retries") { Description = "Extra attempts after a timeout or bad reply.", DefaultValueFactory = _ => 0 };
    public readonly Option<bool> Trace = new("--trace") { Description = "Show every byte sent and received with timing." };

    public ConnectionOptions()
    {
        FramingOpt.AcceptOnlyFromAmong("rtu", "ascii", "tcp");
        ParityOpt.AcceptOnlyFromAmong("none", "even", "odd");
    }

    public void AddTo(Command command)
    {
        foreach (var o in new Option[] { Tcp, Udp, Tls, Serial, FramingOpt, Baud, ParityOpt, DataBits, StopBits, Unit, Timeout, Retries, Trace })
            command.Add(o);
        TlsOpts.AddClientOptions(command);
    }

    public byte GetUnit(ParseResult r)
    {
        var v = Numbers.Parse(r.GetValue(Unit)!, "--unit");
        return v is >= 0 and <= 255 ? (byte)v : throw new UsageException($"--unit {v} is outside 0–255.");
    }

    public ModbusMaster CreateMaster(ParseResult r, TextWriter output, TimeSpan? timeoutOverride = null)
    {
        var targets = new[] { r.GetValue(Tcp), r.GetValue(Udp), r.GetValue(Tls), r.GetValue(Serial) }.Count(t => t is not null);
        if (targets != 1)
            throw new UsageException("Give exactly one of --tcp, --udp, --tls or --serial.");
        if (r.GetValue(Tls) is null && TlsOpts.AnyGiven(r))
            throw new UsageException("--cert, --ca and --insecure are for --tls connections.");

        var framingText = r.GetValue(FramingOpt);
        IModbusTransport transport;
        FramingMode framing;
        SerialTiming? timing = null;

        if (r.GetValue(Serial) is { } portName)
        {
            (var settings, framing) = GetSerialSettings(r, portName);
            transport = new SerialTransport(settings);
            timing = SerialTiming.ForBaudRate(settings.BaudRate, settings.BitsPerCharacter);
        }
        else
        {
            framing = NetworkFraming(framingText);
            if (r.GetValue(Tcp) is { } tcp)
            {
                var (host, port) = ParseHostPort(tcp);
                transport = new TcpTransport(host, port);
            }
            else if (r.GetValue(Tls) is { } tls)
            {
                var (host, port) = ParseHostPort(tls, ModbusSecurity.DefaultPort);
                transport = new TcpTransport(host, port, tls: TlsOpts.GetClientOptions(r, output));
            }
            else
            {
                var (host, port) = ParseHostPort(r.GetValue(Udp)!);
                transport = new UdpTransport(host, port);
            }
        }

        var master = new ModbusMaster(transport, framing, new MasterOptions
        {
            ResponseTimeout = timeoutOverride ?? TimeSpan.FromMilliseconds(r.GetValue(Timeout)),
            Retries = Math.Max(0, r.GetValue(Retries)),
            SerialTiming = timing,
        });

        if (r.GetValue(Trace)) AttachTrace(master, output);
        return master;
    }

    /// <summary>A link option (--tcp, --udp, --tls or --serial) was given.</summary>
    public bool HasLink(ParseResult r) => new[] { r.GetValue(Tcp), r.GetValue(Udp), r.GetValue(Tls), r.GetValue(Serial) }.Any(t => t is not null);

    /// <summary>Prints every byte sent and received with timing (--trace).</summary>
    public static void AttachTrace(ModbusMaster master, TextWriter output)
    {
        long? origin = null;
        master.Traffic += e =>
        {
            origin ??= e.TimestampUs;
            var ms = (e.TimestampUs - origin.Value) / 1000.0;
            output.WriteLine($"  {(e.Direction == TrafficDirection.Sent ? "TX" : "RX")} {ms,10:0.000} ms  {Convert.ToHexString(e.Data).Chunk(2).Select(c => new string(c)).Aggregate((a, b) => a + " " + b)}");
        };
    }

    /// <summary>Serial settings and framing from the serial options, with the [MB-SL] defaults.</summary>
    public (SerialSettings Settings, FramingMode Framing) GetSerialSettings(ParseResult r, string portName)
    {
        var framing = r.GetValue(FramingOpt) switch
        {
            null or "rtu" => FramingMode.Rtu,
            "ascii" => FramingMode.Ascii,
            _ => throw new UsageException("MBAP (tcp) framing isn't used on serial lines; choose rtu or ascii."),
        };
        return (GetSerialSettings(r, portName, framing), framing);
    }

    /// <summary>Serial settings for a given framing (ASCII defaults to 7 data bits).</summary>
    public SerialSettings GetSerialSettings(ParseResult r, string portName, FramingMode framing)
    {
        var parity = r.GetValue(ParityOpt) switch { "none" => Parity.None, "odd" => Parity.Odd, _ => Parity.Even };
        var dataBits = r.GetValue(DataBits) ?? (framing == FramingMode.Ascii ? 7 : 8);
        var stopBits = (r.GetValue(StopBits) ?? (parity == Parity.None ? 2 : 1)) switch
        {
            1 => System.IO.Ports.StopBits.One,
            2 => System.IO.Ports.StopBits.Two,
            var s => throw new UsageException($"--stop-bits {s} must be 1 or 2."),
        };
        return new SerialSettings(portName, r.GetValue(Baud), parity, dataBits, stopBits);
    }

    public static FramingMode NetworkFraming(string? text) => text switch
    {
        null or "tcp" => FramingMode.Tcp,
        "rtu" => FramingMode.Rtu,
        _ => FramingMode.Ascii,
    };

    internal static (string Host, int Port) ParseHostPort(string text, int defaultPort = TcpTransport.DefaultPort)
    {
        var port = defaultPort;
        var host = text;
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            if (close < 0) throw new UsageException($"Bad address '{text}'.");
            host = text[1..close];
            if (close + 1 < text.Length)
            {
                if (text[close + 1] != ':') throw new UsageException($"Bad address '{text}'.");
                port = ParsePort(text[(close + 2)..]);
            }
        }
        else if (text.Count(c => c == ':') == 1)
        {
            var colon = text.IndexOf(':');
            host = text[..colon];
            port = ParsePort(text[(colon + 1)..]);
        }
        if (host.Length == 0) throw new UsageException($"Bad address '{text}'.");
        return (host, port);
    }

    private static int ParsePort(string s) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and <= 65535
            ? p
            : throw new UsageException($"Bad port '{s}'.");
}

/// <summary>Certificate options for [MB-SEC] TLS, as a client (--tls) or a server (--tls-listen).</summary>
internal sealed class TlsOptions
{
    public readonly Option<string?> Cert = new("--cert") { Description = "Our certificate with its private key: .pfx/.p12, or PEM (key in the same file or --key)." };
    public readonly Option<string?> Key = new("--key") { Description = "PEM private key for a PEM --cert." };
    public readonly Option<string?> Password = new("--cert-password") { Description = "Password of the .pfx or encrypted PEM key." };
    public readonly Option<string?> Ca = new("--ca") { Description = "CA certificate(s) to trust for the other side (PEM, DER or PFX). Default: Windows trusted roots." };
    public readonly Option<bool> Insecure = new("--insecure") { Description = "Accept any server certificate (testing only; still encrypted)." };
    public readonly Option<string?> ServerName = new("--server-name") { Description = "Name to check the server certificate against. Default: the host given." };
    public readonly Option<bool> NoClientCert = new("--no-client-cert") { Description = "Let clients connect without a certificate (breaks [MB-SEC] mutual authentication; for testing clients)." };
    public readonly Option<string[]> Roles = new("--role") { Description = "[MB-SEC] role rule role=codes, e.g. operator=read,6 or engineer=* (repeat for each role). Codes: numbers, read, write, diag, *. Without rules any trusted client may do anything.", AllowMultipleArgumentsPerToken = false };

    public void AddClientOptions(Command c)
    {
        foreach (var o in new Option[] { Cert, Key, Password, Ca, Insecure, ServerName }) c.Add(o);
    }

    public void AddServerOptions(Command c)
    {
        foreach (var o in new Option[] { Cert, Key, Password, Ca, NoClientCert, Roles }) c.Add(o);
    }

    public bool AnyGiven(ParseResult r) => r.GetValue(Cert) is not null || r.GetValue(Ca) is not null || r.GetValue(Insecure);

    public TlsClientOptions GetClientOptions(ParseResult r, TextWriter output)
    {
        var cert = LoadOwn(r, required: false);
        if (cert is null && !r.GetValue(Insecure))
            output.WriteLine("Note: no --cert given; [MB-SEC] servers require a client certificate and will refuse the session.");
        return new TlsClientOptions
        {
            ClientCertificate = cert,
            TrustedRoots = LoadCa(r),
            AllowUntrusted = r.GetValue(Insecure),
            ServerName = r.GetValue(ServerName),
        };
    }

    public TlsServerOptions GetServerOptions(ParseResult r) => new()
    {
        Certificate = LoadOwn(r, required: true)!,
        TrustedClientRoots = LoadCa(r),
        RequireClientCertificate = !r.GetValue(NoClientCert),
    };

    public Engine.Simulation.RoleAuthorization? GetRoles(ParseResult r)
    {
        var rules = r.GetValue(Roles) ?? [];
        if (rules.Length == 0) return null;
        try { return Engine.Simulation.RoleAuthorization.Parse(rules); }
        catch (FormatException ex) { throw new UsageException(ex.Message); }
    }

    private X509Certificate2? LoadOwn(ParseResult r, bool required)
    {
        if (r.GetValue(Cert) is not { } path)
            return required ? throw new UsageException("A TLS server needs --cert (make test certificates with 'mbtb cert').") : null;
        try { return ModbusSecurity.LoadCertificate(path, r.GetValue(Password), r.GetValue(Key)); }
        catch (Exception ex) when (ex is CryptographicException or IOException or ArgumentException)
        {
            throw new UsageException($"--cert {path}: {ex.Message}");
        }
    }

    private X509Certificate2Collection? LoadCa(ParseResult r)
    {
        if (r.GetValue(Ca) is not { } path) return null;
        try { return ModbusSecurity.LoadAuthorities(path); }
        catch (Exception ex) when (ex is CryptographicException or IOException or ArgumentException)
        {
            throw new UsageException($"--ca {path}: {ex.Message}");
        }
    }
}

internal static class Numbers
{
    /// <summary>Parses decimal or 0x-prefixed hex.</summary>
    public static long Parse(string text, string what)
    {
        var t = text.Trim().Replace("_", "");
        var ok = t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(t[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v)
            : long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v);
        return ok ? v : throw new UsageException($"{what}: '{text}' is not a number.");
    }

    public static ushort ParseUShort(string text, string what)
    {
        var v = Parse(text, what);
        return v is >= 0 and <= ushort.MaxValue ? (ushort)v : throw new UsageException($"{what} {v} is outside 0–65535.");
    }
}
