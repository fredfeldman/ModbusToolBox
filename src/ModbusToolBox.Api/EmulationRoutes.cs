using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Api;

/// <summary>
/// Emulation and simulator control (PLAN.md §3.11): start and stop, points, states, power cycles, faults,
/// register tables and the activity log; and the event WebSocket. Emulator and simulator writes are always
/// allowed: they are ours, not field devices.
/// </summary>
internal static class EmulationRoutes
{
    public static void Map(RouteGroupBuilder api)
    {
        MapPlant(api.MapGroup("/emulation").WithTags("Emulation"), "Emulation", "emulated devices", ws => ws.Emulation);
        MapPlant(api.MapGroup("/simulator").WithTags("Simulator"), "Simulator", "simulator", ws => ws.Simulator);

        api.MapGet("/events", EventsAsync)
            .WithName("Events").WithTags("Events")
            .WithSummary("WebSocket of live events. Connect with ?topic=traffic&topic=emulation, or send {\"subscribe\": [...]} / {\"unsubscribe\": [...]}. " +
                         "Each text message is {\"topic\", \"time\", \"data\"}: traffic records in the .jsonl log's shape, emulation activity entries.")
            .Produces(StatusCodes.Status101SwitchingProtocols).Problems(400);
    }

    private static void MapPlant(RouteGroupBuilder g, string name, string what, Func<ApiWorkspace, ApiPlantSlot> slotOf)
    {
        g.MapGet("", (IApiHost h) => slotOf(h.Workspace).Describe())
            .WithName($"Get{name}")
            .WithSummary($"Whether the {what} run, where they listen and their devices.");
        g.MapPost("/start", async (IApiHost h, [FromBody] ApiPlantStart? body, CancellationToken ct) =>
            {
                var slot = slotOf(h.Workspace);
                var (plant, sources) = h.Workspace.BuildPlant(body, slot);
                var started = await slot.StartAsync(plant, sources, ct);
                return TypedResults.Ok(started.Describe());
            })
            .WithName($"Start{name}")
            .WithSummary($"Start the {what}: a plant file, tcp or udp with a profile and units, or (with an empty body) the project's {name} setup.")
            .Problems(400, 403, 404, 409);
        g.MapPost("/stop", async (IApiHost h) =>
            {
                await slotOf(h.Workspace).StopAsync();
                return TypedResults.NoContent();
            })
            .WithName($"Stop{name}")
            .WithSummary($"Stop the {what}, if they run.");
        g.MapGet("/activity", (IApiHost h, long? after, int? limit) => Activity(slotOf(h.Workspace), null, after, limit))
            .WithName($"{name}Activity")
            .WithSummary("The activity log (the last 1000 entries): requests and replies, connections, state changes. ?after=SEQ gives only newer ones.")
            .Problems(409);

        var d = g.MapGroup("/devices/{id}");
        d.MapGet("", (IApiHost h, string id) => ApiPlant.DescribeDevice(slotOf(h.Workspace).Running.GetDevice(id)))
            .WithName($"Get{name}Device")
            .WithSummary("One device: unit, profile, state.")
            .Problems(404, 409);
        d.MapGet("/activity", (IApiHost h, string id, long? after, int? limit) =>
            {
                var plant = slotOf(h.Workspace).Running;
                return Activity(slotOf(h.Workspace), plant.GetDevice(id).Id, after, limit);
            })
            .WithName($"{name}DeviceActivity")
            .WithSummary("The activity log of one device.")
            .Problems(404, 409);
        d.MapGet("/points", (IApiHost h, string id) =>
            {
                var rt = Runtime(slotOf(h.Workspace).Running.GetDevice(id));
                rt.Refresh();
                return rt.Points.Select(p => Point(rt, p)).ToList();
            })
            .WithName($"Read{name}Points")
            .WithSummary("Every point of a device as the device sees it now.")
            .Problems(400, 404, 409);
        d.MapGet("/points/{point}", (IApiHost h, string id, string point) =>
            {
                var rt = Runtime(slotOf(h.Workspace).Running.GetDevice(id));
                rt.Refresh();
                return Point(rt, FindPoint(rt, point));
            })
            .WithName($"Read{name}Point")
            .WithSummary("One point of a device as the device sees it now.")
            .Problems(400, 404, 409);
        d.MapPut("/points/{point}", (IApiHost h, string id, string point, ApiPointWrite body) =>
            {
                var rt = Runtime(slotOf(h.Workspace).Running.GetDevice(id));
                var p = FindPoint(rt, point);
                var text = body.Value.ValueKind switch
                {
                    JsonValueKind.String => body.Value.GetString()!,
                    JsonValueKind.Number => body.Value.GetRawText(),
                    JsonValueKind.True => "ON",
                    JsonValueKind.False => "OFF",
                    _ => throw ApiException.BadRequest("value must be a number, a string or a boolean."),
                };
                try { rt.SetPoint(p.Name, text); }
                catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
                {
                    throw ApiException.BadRequest(ex.Message);
                }
                return Point(rt, p);
            })
            .WithName($"Set{name}Point")
            .WithSummary("Force a point's value as the device holds it (engineering units, an enum label, ON/OFF or text). A value source on the point keeps overriding it; write rules don't run.")
            .Problems(400, 404, 409);
        d.MapPost("/state", (IApiHost h, string id, ApiForceState body) =>
            {
                var dev = slotOf(h.Workspace).Running.GetDevice(id);
                var rt = Runtime(dev);
                if (rt.States.Count == 0) throw ApiException.BadRequest($"Device '{dev.Id}' has no state machine.");
                try { rt.ForceState(body.State); }
                catch (ArgumentException) { throw ApiException.BadRequest($"No state '{body.State}'.", $"States: {string.Join(", ", rt.States)}."); }
                return ApiPlant.DescribeDevice(dev);
            })
            .WithName($"Force{name}State")
            .WithSummary("Put the device's state machine in a state.")
            .Problems(400, 404, 409);
        d.MapPost("/power-cycle", (IApiHost h, string id) =>
            {
                var dev = slotOf(h.Workspace).Running.GetDevice(id);
                dev.Device.PowerCycle();
                return ApiPlant.DescribeDevice(dev);
            })
            .WithName($"PowerCycle{name}Device")
            .WithSummary("Power-cycle a device: volatile points back to their start values, the state machine to its first state, counters cleared.")
            .Problems(404, 409);

        d.MapGet("/faults", (IApiHost h, string id) => Faults(slotOf(h.Workspace).Running.GetDevice(id)))
            .WithName($"List{name}Faults")
            .WithSummary("The fault rules that apply to a device: its own and its endpoint's.")
            .Problems(404, 409);
        d.MapPost("/faults", (IApiHost h, string id, ApiFaultAdd body) =>
            {
                var dev = slotOf(h.Workspace).Running.GetDevice(id);
                FaultRule rule;
                try { rule = FaultRule.Parse(body.Rule); }
                catch (FormatException ex) { throw ApiException.BadRequest($"Fault '{body.Rule}': {ex.Message}"); }
                if (rule.UnitId is { } u && u != dev.Device.UnitId)
                    throw ApiException.BadRequest($"The rule names unit {u}; device '{dev.Id}' is unit {dev.Device.UnitId}.");
                dev.Endpoint.Simulator.Faults.Add(rule with { UnitId = dev.Device.UnitId });
                return Faults(dev);
            })
            .WithName($"Add{name}Fault")
            .WithSummary("Add a fault rule for a device, in the simulator's syntax: exception=CODE, delay=MS, drop, crc, … with fc=, address=, every=, percent=, times=.")
            .Problems(400, 404, 409);
        d.MapDelete("/faults", (IApiHost h, string id) =>
            {
                var dev = slotOf(h.Workspace).Running.GetDevice(id);
                var faults = dev.Endpoint.Simulator.Faults;
                foreach (var r in faults.Rules.Where(r => r.UnitId == dev.Device.UnitId).ToList()) faults.Remove(r);
                return Faults(dev);
            })
            .WithName($"Clear{name}Faults")
            .WithSummary("Remove the device's own fault rules (the endpoint's stay).")
            .Problems(404, 409);

        d.MapGet("/registers", (IApiHost h, string id, string? table, int? address, int? count) =>
            {
                var dev = slotOf(h.Workspace).Running.GetDevice(id);
                var t = table is null ? ApiTable.Holding
                    : Enum.TryParse<ApiTable>(table, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed
                    : throw ApiException.BadRequest($"table must be holding, input, coils or discrete, not '{table}'.");
                var (start, n) = Range(address ?? 0, count ?? 1);
                var data = dev.Device.Data;
                return IsBits(t)
                    ? new ApiRegisters(dev.Id, t, start, null, data.ReadBits(ToDataTable(t), (ushort)start, n))
                    : new ApiRegisters(dev.Id, t, start, data.ReadRegisters(ToDataTable(t), (ushort)start, n), null);
            })
            .WithName($"Read{name}Registers")
            .WithSummary("Read a device's table as it holds it (?table=holding|input|coils|discrete&address=&count=, at most 2000), value sources applied.")
            .Problems(400, 404, 409);
        d.MapPut("/registers", (IApiHost h, string id, ApiRegisterWrite body) =>
            {
                var dev = slotOf(h.Workspace).Running.GetDevice(id);
                var bits = IsBits(body.Table);
                if (bits ? body.Bits is not { Length: > 0 } || body.Registers is not null : body.Registers is not { Length: > 0 } || body.Bits is not null)
                    throw ApiException.BadRequest(bits ? "Coils and discrete inputs take bits: [true, false, …]." : "Holding and input registers take registers: [1, 2, …].");
                var (start, _) = Range(body.Address, bits ? body.Bits!.Length : body.Registers!.Length);
                var data = dev.Device.Data;
                if (bits) data.WriteBits(ToDataTable(body.Table), (ushort)start, body.Bits);
                else data.WriteRegisters(ToDataTable(body.Table), (ushort)start, body.Registers);
                return TypedResults.NoContent();
            })
            .WithName($"Set{name}Registers")
            .WithSummary("Put values straight into a device's table (inputs too): no write rules, no range checks. A value source on an address keeps overriding it.")
            .Problems(400, 404, 409);
    }

    private static RouteHandlerBuilder Problems(this RouteHandlerBuilder b, params int[] codes)
    {
        foreach (var c in codes) b.ProducesProblem(c);
        return b;
    }

    private static IReadOnlyList<ApiActivity> Activity(ApiPlantSlot slot, string? device, long? after, int? limit)
    {
        if (limit is < 1) throw ApiException.BadRequest("limit must be at least 1.");
        return slot.Running.Activity(device, after ?? 0, Math.Min(limit ?? ApiPlant.ActivityCapacity, ApiPlant.ActivityCapacity));
    }

    private static DeviceRuntime Runtime(ApiPlantDevice d) =>
        d.Device.Runtime ?? throw ApiException.BadRequest($"Device '{d.Id}' ({d.Device.Profile.Name}) has no points or state machine.",
            "Use /registers for its tables.");

    private static PointDefinition FindPoint(DeviceRuntime rt, string name) =>
        rt.FindPoint(name) ?? throw ApiException.NotFound($"No point '{name}'.");

    private static ApiEmulatedPoint Point(DeviceRuntime rt, PointDefinition p)
    {
        var display = rt.Display(p);
        var raw = rt.Snapshot().First(s => s.Point == p).Raw;
        if (p.Type == ValueFormat.Ascii && !p.IsBit)
            return new ApiEmulatedPoint(p.Name, null, display.Trim('"'), display, raw, p.Unit);
        var v = rt.ReadValue(p);
        return new ApiEmulatedPoint(p.Name, double.IsFinite(v) ? v : null, null, display, raw, p.Unit);
    }

    private static List<ApiFault> Faults(ApiPlantDevice d)
    {
        var faults = d.Endpoint.Simulator.Faults;
        return [.. faults.Rules.Where(r => r.UnitId is null || r.UnitId == d.Device.UnitId)
            .Select(r => new ApiFault(r.ToString(), r.UnitId is null ? "endpoint" : "device", faults.FiredCount(r)))];
    }

    private static bool IsBits(ApiTable t) => t is ApiTable.Coils or ApiTable.Discrete;

    private static DataTable ToDataTable(ApiTable t) => t switch
    {
        ApiTable.Coils => DataTable.Coils,
        ApiTable.Discrete => DataTable.DiscreteInputs,
        ApiTable.Input => DataTable.InputRegisters,
        _ => DataTable.HoldingRegisters,
    };

    private static (int Start, int Count) Range(int address, int count)
    {
        if (address is < 0 or > ushort.MaxValue) throw ApiException.BadRequest($"address {address} is outside 0–65535.");
        if (count is < 1 or > 2000) throw ApiException.BadRequest("count must be 1–2000.");
        if (address + count > ushort.MaxValue + 1) throw ApiException.BadRequest("The range runs past address 65535.");
        return (address, count);
    }

    // ---------------- events ----------------

    private static async Task EventsAsync(HttpContext ctx, IApiHost h, [FromQuery(Name = "topic")] string[]? topics)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            await ApiException.BadRequest("This is a WebSocket.", "Connect with a WebSocket client (ws://localhost:PORT/api/v1/events), with the same bearer token.")
                .ToResult().ExecuteAsync(ctx);
            return;
        }
        var initial = (topics ?? []).SelectMany(t => t.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
        if (ApiEvents.Unknown(initial) is { Count: > 0 } bad)
        {
            await ApiException.BadRequest("Unknown topic.", $"{string.Join("; ", bad)}. Topics: {string.Join(", ", ApiEvents.Topics)}.").ToResult().ExecuteAsync(ctx);
            return;
        }

        using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
        using var subscriber = h.Workspace.Events.Subscribe();
        subscriber.Subscribe(initial);
        subscriber.Offer(Subscribed(subscriber));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);

        var receiving = ReceiveAsync(socket, subscriber, stop.Token);
        try
        {
            await foreach (var message in subscriber.Messages.ReadAllAsync(stop.Token))
            {
                await socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, stop.Token);
            }
            // The channel completes only when the subscriber was cut off.
            if (subscriber.Overflowed && socket.State == WebSocketState.Open)
                await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Too slow: events came faster than they were read.", CancellationToken.None);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        finally
        {
            await stop.CancelAsync();
            try { await receiving; } catch (Exception) { /* the socket is gone either way */ }
        }
    }

    /// <summary>Reads the client's subscribe/unsubscribe messages until it closes; then stops the sender.</summary>
    private static async Task ReceiveAsync(WebSocket socket, ApiEventSubscriber subscriber, CancellationToken ct)
    {
        var buffer = new byte[4096];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        if (socket.State == WebSocketState.CloseReceived)
                            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                        subscriber.Dispose(); // completes the sender's loop
                        return;
                    }
                    message.Write(buffer, 0, result.Count);
                    if (message.Length > 64 * 1024) throw new WebSocketException("Message too long.");
                } while (!result.EndOfMessage);

                subscriber.Offer(Handle(message.ToArray(), subscriber));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            subscriber.Dispose();
        }
    }

    private static string Handle(byte[] text, ApiEventSubscriber subscriber)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var add = Names(root, "subscribe");
            var remove = Names(root, "unsubscribe");
            if (add is null && remove is null) return Error("Send {\"subscribe\": [topics]} or {\"unsubscribe\": [topics]}.");
            if (ApiEvents.Unknown(add ?? []) is { Count: > 0 } bad)
                return Error($"{string.Join("; ", bad)}. Topics: {string.Join(", ", ApiEvents.Topics)}.");
            subscriber.Subscribe(add ?? []);
            subscriber.Unsubscribe(remove ?? []);
            return Subscribed(subscriber);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Error("Messages must be JSON, e.g. {\"subscribe\": [\"traffic\"]}.");
        }
    }

    private static List<string>? Names(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var v)
            ? v.ValueKind == JsonValueKind.Array ? [.. v.EnumerateArray().Select(e => e.GetString() ?? "")] : [v.GetString() ?? ""]
            : null;

    private static string Subscribed(ApiEventSubscriber s) =>
        ApiEvents.Message("subscribed", new { topics = s.Topics, available = ApiEvents.Topics });

    private static string Error(string message) => ApiEvents.Message("error", new { message });
}
