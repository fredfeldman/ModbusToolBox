using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Engine.Tags;
using ModbusToolBox.Project;
using ModbusToolBox.Protocol;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Api;

/// <summary>Project, connections, devices and the master routes: read, write, raw and points (PLAN.md §3.11).</summary>
internal static class MasterRoutes
{
    public static void Map(RouteGroupBuilder api)
    {
        // ---- project ----
        api.MapGet("/project", (IApiHost h) => h.Workspace.DescribeProject() is { } p ? Results.Ok(p) : NoProject())
            .WithName("GetProject").WithTags("Project")
            .WithSummary("The open project: its name, file, connections and devices.")
            .Produces<ApiProject>().Problems(404);
        api.MapPost("/project/open", (IApiHost h, ApiOpenProject body) => h.Workspace.OpenProjectAsync(body.Path))
            .WithName("OpenProject").WithTags("Project")
            .WithSummary("Open a project file under a folder the API may open; its connections and devices become addressable by name.")
            .Problems(400, 403, 404);

        // ---- connections ----
        api.MapGet("/connections", (IApiHost h) => h.Workspace.Connections().Select(c => Describe(h.Workspace, c.Connection, c.Source)).ToList())
            .WithName("ListConnections").WithTags("Connections")
            .WithSummary("The project's connections and those added through the API.");
        api.MapPost("/connections", (IApiHost h, ProjectConnection body) =>
            {
                var c = h.Workspace.AddConnection(body);
                return TypedResults.Created($"{ApiServer.BasePath}/connections/{Uri.EscapeDataString(c.Name)}", Describe(h.Workspace, c, ApiConnectionSource.Api));
            })
            .WithName("AddConnection").WithTags("Connections")
            .WithSummary("Add a connection for this session, with the fields of a project connection. Set allowWrites to write through it.")
            .Problems(400, 403, 409);
        api.MapDelete("/connections/{name}", async (IApiHost h, string name) =>
            {
                await h.Workspace.RemoveConnectionAsync(name);
                return TypedResults.NoContent();
            })
            .WithName("RemoveConnection").WithTags("Connections")
            .WithSummary("Remove a connection added through the API and close its link.")
            .Problems(404, 409);

        api.MapPost("/connections/{name}/read", ReadAsync)
            .WithName("Read").WithTags("Master")
            .WithSummary("Read coils, discrete inputs or registers, decoded as a type.")
            .Problems(400, 404, 502, 504);
        api.MapPost("/connections/{name}/write", WriteAsync)
            .WithName("Write").WithTags("Master")
            .WithSummary("Write coils or holding registers. The connection must allow writes.")
            .Problems(400, 403, 404, 502, 504);
        api.MapPost("/connections/{name}/raw", RawAsync)
            .WithName("SendRaw").WithTags("Master")
            .WithSummary("Send a request PDU as it is and get the reply PDU. Anything but a read counts as a write.")
            .Problems(400, 403, 404, 502, 504);

        // ---- devices and points ----
        api.MapGet("/devices", (IApiHost h) => (h.Workspace.Project.Project?.Devices ?? [])
                .Select(d => new ApiDevice(d.Name, d.Connection, d.Unit, d.Profile, d.Points)).ToList())
            .WithName("ListDevices").WithTags("Devices")
            .WithSummary("The project's devices.");
        api.MapGet("/devices/{device}/points", (IApiHost h, string device, [FromQuery(Name = "name")] string[]? names, CancellationToken ct) =>
                ReadPointsAsync(h.Workspace, device, names is { Length: > 0 } ? names : null, ct))
            .WithName("ReadPoints").WithTags("Devices")
            .WithSummary("Read points of a device by name (repeat ?name=), or all of its profile's.")
            .Problems(400, 404);
        api.MapPost("/devices/{device}/poll", (IApiHost h, string device, CancellationToken ct) => ReadPointsAsync(h.Workspace, device, null, ct, useTagMap: true))
            .WithName("PollDevice").WithTags("Devices")
            .WithSummary("Read the device's tag map once (its points, or all of its profile's).")
            .Problems(400, 404);
        api.MapGet("/devices/{device}/points/{point}", ReadPointAsync)
            .WithName("ReadPoint").WithTags("Devices")
            .WithSummary("Read one point: scaled, typed, with its unit and enum label.")
            .Problems(400, 404, 502, 504);
        api.MapPut("/devices/{device}/points/{point}", WritePointAsync)
            .WithName("WritePoint").WithTags("Devices")
            .WithSummary("Write one point in engineering units or as an enum label. The device's connection must allow writes.")
            .Problems(400, 403, 404, 502, 504);
    }

    private static RouteHandlerBuilder Problems(this RouteHandlerBuilder b, params int[] codes)
    {
        foreach (var c in codes) b.ProducesProblem(c);
        return b;
    }

    private static IResult NoProject() => ApiException.NotFound("No project is open.", "Open one with POST /project/open or start with --project.").ToResult();

    private static ApiConnection Describe(ApiWorkspace ws, ProjectConnection c, ApiConnectionSource source) =>
        new(c.Name, c.Describe(), source, c.AllowWrites, ws.Links.IsOpen(c.Name));

    // ---------------- read / write / raw ----------------

    private static async Task<ApiReadResult> ReadAsync(IApiHost h, string name, ApiReadRequest body, CancellationToken ct)
    {
        var ws = h.Workspace;
        var (conn, _, baseDir) = ws.GetConnection(name);
        var unit = CheckUnit(body.Unit);
        var start = CheckAddress(body.Address);
        if (body.Count < 1) throw ApiException.BadRequest("count must be at least 1.");
        var bits = body.Table is ApiTable.Coils or ApiTable.Discrete;
        var quantity = bits || body.Type == ValueFormat.Ascii ? (long)body.Count : (long)body.Count * ValueFormats.Width(body.Type);
        if (quantity > ushort.MaxValue) throw ApiException.BadRequest("Too many values.");
        ModbusRequest request = body.Table switch
        {
            ApiTable.Coils => new ReadBitsRequest(FunctionCode.ReadCoils, start, (ushort)quantity),
            ApiTable.Discrete => new ReadBitsRequest(FunctionCode.ReadDiscreteInputs, start, (ushort)quantity),
            ApiTable.Input => new ReadRegistersRequest(FunctionCode.ReadInputRegisters, start, (ushort)quantity),
            _ => new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, start, (ushort)quantity),
        };
        CheckLimits(request);
        if (unit == ModbusLimits.BroadcastAddress && conn.FramingMode != FramingMode.Tcp)
            throw ApiException.BadRequest("Unit 0 is the serial broadcast address; nothing answers a read to it.");

        var t = await ws.Links.UseAsync(name, conn, baseDir, m => m.ExecuteAsync(unit, request, ct), ct);
        if (!t.IsSuccess) throw ApiException.FromTransaction(t, conn.Name);

        var order = (WordOrder)(int)body.WordOrder;
        ushort[]? regs = null;
        bool[]? bitValues = null;
        double?[]? values = null;
        string? text = null;
        if (t.Response is ReadBitsResponse b) bitValues = b.Values;
        else if (t.Response is ReadRegistersResponse r)
        {
            regs = r.Values;
            if (body.Type == ValueFormat.Ascii) text = RegisterConverter.ToAsciiString(regs);
            else
            {
                var width = ValueFormats.Width(body.Type);
                values = [.. Enumerable.Range(0, regs.Length / width).Select(i => Decode(regs.AsSpan(i * width, width), body.Type, order))];
            }
        }
        return new ApiReadResult(conn.Name, unit, FunctionCodeInfo.Describe((byte)request.Function), start, (int)quantity,
            regs, bitValues, values, text, t.RoundTrip?.TotalMilliseconds, t.Attempts);
    }

    private static async Task<ApiWriteResult> WriteAsync(IApiHost h, string name, ApiWriteRequest body, CancellationToken ct)
    {
        var ws = h.Workspace;
        var (conn, _, baseDir) = ws.GetConnection(name);
        CheckWrites(conn);
        var unit = CheckUnit(body.Unit);
        var start = CheckAddress(body.Address);
        var given = new object?[] { body.Registers, body.Values, body.Text, body.Coils }.Count(x => x is not null);
        if (given != 1) throw ApiException.BadRequest("Give exactly one of registers, values, text or coils.");

        ModbusRequest request;
        if (body.Table == ApiWriteTable.Coils)
        {
            if (body.Coils is not { Length: > 0 } coils) throw ApiException.BadRequest("Coils are written with coils: [true, false, …].");
            request = coils.Length == 1 && !body.Multiple ? WriteSingleCoilRequest.Create(start, coils[0]) : new WriteMultipleCoilsRequest(start, coils);
        }
        else
        {
            if (body.Coils is not null) throw ApiException.BadRequest("coils are for table coils; give registers, values or text for holding registers.");
            var order = (WordOrder)(int)body.WordOrder;
            ushort[] regs;
            try
            {
                regs = body.Registers ?? (body.Text is { } s
                    ? RegisterConverter.FromAsciiString(s, (s.Length + 1) / 2)
                    : [.. body.Values!.SelectMany(v => Encode(v, body.Type, order))]);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                throw ApiException.BadRequest(ex is OverflowException ? "A value is too large for its type." : ex.Message);
            }
            if (regs.Length == 0) throw ApiException.BadRequest("Nothing to write.");
            request = regs.Length == 1 && !body.Multiple ? new WriteSingleRegisterRequest(start, regs[0]) : new WriteMultipleRegistersRequest(start, regs);
        }
        CheckLimits(request);
        var t = await ws.Links.UseAsync(name, conn, baseDir, m => m.ExecuteAsync(unit, request, ct), ct);
        return WriteResult(t, conn.Name, null, start, request);
    }

    private static async Task<ApiRawResult> RawAsync(IApiHost h, string name, ApiRawRequest body, CancellationToken ct)
    {
        var ws = h.Workspace;
        var (conn, _, baseDir) = ws.GetConnection(name);
        var unit = CheckUnit(body.Unit);
        byte[] pdu;
        try { pdu = Convert.FromHexString(new string([.. body.Pdu.Where(c => !char.IsWhiteSpace(c) && c is not ('-' or ':'))])); }
        catch (FormatException) { throw ApiException.BadRequest("pdu must be hex bytes, e.g. \"03 0000 000A\"."); }
        if (pdu.Length is 0 or > ModbusLimits.MaxPduLength)
            throw ApiException.BadRequest($"A PDU is 1–{ModbusLimits.MaxPduLength} bytes [MB-AP] §4.1.");
        if (!IsRead(pdu)) CheckWrites(conn, "Raw requests other than reads count as writes.");

        // The bytes go out exactly as given: decoded when that round-trips (so replies decode fully), else as they are.
        ModbusRequest request;
        try
        {
            var decoded = ModbusPdu.DecodeRequest(pdu);
            request = decoded.ToPdu().AsSpan().SequenceEqual(pdu) ? decoded : new RawRequest(pdu[0], pdu[1..]);
        }
        catch (ModbusFormatException) { request = new RawRequest(pdu[0], pdu[1..]); }

        var t = await ws.Links.UseAsync(name, conn, baseDir, m => m.ExecuteAsync(unit, request, ct), ct);
        if (t.Outcome is not (TransactionOutcome.Success or TransactionOutcome.ExceptionResponse or TransactionOutcome.NoResponseExpected))
            throw ApiException.FromTransaction(t, conn.Name);
        var ex = t.Response as ExceptionResponse;
        return new ApiRawResult(conn.Name, unit, FunctionCodeInfo.Describe(pdu[0]), Convert.ToHexString(pdu),
            t.Response is null ? null : Convert.ToHexString(t.Response.ToPdu()), ApiException.JsonName(t.Outcome.ToString()),
            ex is null ? null : new ApiModbusException((byte)ex.Code, ApiException.JsonName(ex.Code.ToString())),
            t.RoundTrip?.TotalMilliseconds, t.Attempts);
    }

    // ---------------- points ----------------

    private static async Task<ApiPointsResult> ReadPointsAsync(ApiWorkspace ws, string deviceName, string[]? names, CancellationToken ct, bool useTagMap = false)
    {
        var (device, conn, baseDir, profile) = ws.GetDevice(deviceName);
        IEnumerable<string>? only = names is not null ? names : useTagMap ? device.Points : null;
        TagMap map;
        try { map = TagMap.FromProfile(profile, only); }
        catch (KeyNotFoundException ex) { throw ApiException.NotFound(ex.Message); }
        var unit = (byte)device.Unit;
        var values = await ws.Links.UseAsync(conn.Name, conn, baseDir, m => map.ReadAsync(m, unit, ct), ct);
        return new ApiPointsResult(device.Name, conn.Name, unit, profile.Name, [.. values.Select(ToApi)]);
    }

    private static async Task<ApiPointValue> ReadPointAsync(IApiHost h, string device, string point, CancellationToken ct)
    {
        var ws = h.Workspace;
        var (d, conn, baseDir, profile) = ws.GetDevice(device);
        var p = FindPoint(profile, point);
        if (p.Access == PointAccess.WriteOnly) throw ApiException.BadRequest($"{p.Name} is write-only.");
        var block = TagMap.Plan([p]).Single();
        var unit = (byte)d.Unit;
        var t = await ws.Links.UseAsync(conn.Name, conn, baseDir, m => m.ExecuteAsync(unit, block.ToRequest(), ct), ct);
        if (!t.IsSuccess) throw ApiException.FromTransaction(t, conn.Name);
        ushort[] raw = t.Response switch
        {
            ReadRegistersResponse r => r.Values,
            ReadBitsResponse b => [.. b.Values.Select(v => v ? (ushort)1 : (ushort)0)],
            _ => [],
        };
        if (raw.Length < block.Count) throw new ApiException(StatusCodes.Status502BadGateway, $"Unit {unit} sent a short reply.");
        return ToApi(TagMap.Decode(p, raw.AsSpan(p.Address - block.Start, p.Width)));
    }

    private static async Task<ApiWriteResult> WritePointAsync(IApiHost h, string device, string point, ApiPointWrite body, CancellationToken ct)
    {
        var ws = h.Workspace;
        var (d, conn, baseDir, profile) = ws.GetDevice(device);
        CheckWrites(conn);
        var p = FindPoint(profile, point);
        var text = body.Value.ValueKind switch
        {
            JsonValueKind.String => body.Value.GetString()!,
            JsonValueKind.Number => body.Value.GetRawText(),
            JsonValueKind.True => "1",
            JsonValueKind.False => "0",
            _ => throw ApiException.BadRequest("value must be a number, a string or a boolean."),
        };
        ModbusRequest request;
        try { request = TagMap.BuildWrite(p, text); }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException or OverflowException)
        {
            throw ApiException.BadRequest(ex.Message);
        }
        var unit = (byte)d.Unit;
        var t = await ws.Links.UseAsync(conn.Name, conn, baseDir, m => m.ExecuteAsync(unit, request, ct), ct);
        return WriteResult(t, conn.Name, p.Name, p.Address, request);
    }

    private static ApiPointValue ToApi(TagValue v) =>
        new(v.Point.Name, v.Value, v.Text, v.Display, v.Point.Unit, v.Raw, v.Error);

    private static PointDefinition FindPoint(DeviceProfile profile, string name) =>
        profile.Points.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw ApiException.NotFound($"No point '{name}' in {profile.Name}.");

    // ---------------- shared ----------------

    private static ApiWriteResult WriteResult(ModbusTransaction t, string connection, string? point, ushort start, ModbusRequest request)
    {
        if (t.Outcome is not (TransactionOutcome.Success or TransactionOutcome.NoResponseExpected))
            throw ApiException.FromTransaction(t, connection);
        var quantity = request switch
        {
            WriteMultipleRegistersRequest m => m.Values.Length,
            WriteMultipleCoilsRequest c => c.Values.Length,
            _ => 1,
        };
        return new ApiWriteResult(connection, t.UnitId, point, FunctionCodeInfo.Describe((byte)request.Function), start, quantity,
            t.Outcome == TransactionOutcome.Success, t.RoundTrip?.TotalMilliseconds, t.Attempts);
    }

    private static void CheckWrites(ProjectConnection c, string? why = null)
    {
        if (!c.AllowWrites)
            throw ApiException.Forbidden($"Connection '{c.Name}' doesn't allow writes.",
                (why is null ? "" : why + " ") + "Set \"allowWrites\": true on the connection in the project, or add a connection with allowWrites through POST /connections.");
    }

    private static byte CheckUnit(int unit) =>
        unit is >= 0 and <= 255 ? (byte)unit : throw ApiException.BadRequest($"unit {unit} is outside 0–255.");

    private static ushort CheckAddress(int address) =>
        address is >= 0 and <= ushort.MaxValue ? (ushort)address : throw ApiException.BadRequest($"address {address} is outside 0–65535.");

    private static void CheckLimits(ModbusRequest request)
    {
        if (request.Validate() is { } v)
            throw ApiException.BadRequest($"The request breaks a spec limit: {v.Message}", "Use /raw to send it anyway.");
    }

    /// <summary>Function codes that only read: everything else needs a connection that allows writes.</summary>
    internal static bool IsRead(byte[] pdu) => pdu[0] switch
    {
        0x01 or 0x02 or 0x03 or 0x04 or 0x07 or 0x0B or 0x0C or 0x11 or 0x14 or 0x18 => true,
        // FC 08: return query data, the diagnostic register and the counters; not restart, listen-only or clear.
        0x08 => pdu.Length >= 3 && ((pdu[1] << 8) | pdu[2]) is 0x00 or 0x02 or (>= 0x0B and <= 0x12),
        // FC 43: MEI 14 Read Device Identification only.
        0x2B => pdu.Length >= 2 && pdu[1] == 0x0E,
        _ => false,
    };

    private static double? Decode(ReadOnlySpan<ushort> regs, ValueFormat f, WordOrder order)
    {
        switch (f)
        {
            case ValueFormat.S16: return RegisterConverter.ToInt16(regs[0]);
            case ValueFormat.U32: return RegisterConverter.ToUInt32(regs, order);
            case ValueFormat.S32: return RegisterConverter.ToInt32(regs, order);
            case ValueFormat.F32: return Finite(RegisterConverter.ToSingle(regs, order));
            case ValueFormat.U64: return RegisterConverter.ToUInt64(regs, order);
            case ValueFormat.S64: return RegisterConverter.ToInt64(regs, order);
            case ValueFormat.F64: return Finite(RegisterConverter.ToDouble(regs, order));
            case ValueFormat.Bcd:
                try { return RegisterConverter.FromBcd(regs[0]); }
                catch (FormatException) { return null; }
            default: return regs[0];
        }
    }

    // JSON has no NaN or infinity.
    private static double? Finite(double v) => double.IsFinite(v) ? v : null;

    private static ushort[] Encode(double value, ValueFormat f, WordOrder order)
    {
        if (f is ValueFormat.Hex or ValueFormat.Bin) f = ValueFormat.U16;
        var integer = f is not (ValueFormat.F32 or ValueFormat.F64);
        if (integer && value != Math.Floor(value)) throw new FormatException($"{value} isn't a whole number, which {ValueFormats.Name(f)} needs.");
        var text = integer ? ((decimal)value).ToString(System.Globalization.CultureInfo.InvariantCulture) : value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        return ValueFormats.Encode(text, f, order);
    }
}
