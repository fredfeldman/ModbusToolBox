using System.Globalization;
using System.Text.Json;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Monitoring;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Api;

/// <summary>An emulated device of a running plant, under the id the routes use.</summary>
public sealed record ApiPlantDevice(string Id, int EndpointIndex, PlantEndpointRun Endpoint, PlantDevice Definition, SimulatedDevice Device);

/// <summary>
/// A plant started through the API (the emulation or the simulator): its devices by id, and the last
/// <see cref="ActivityCapacity"/> activity entries, which also go to the <c>emulation</c> event topic.
/// </summary>
public sealed class ApiPlant : IAsyncDisposable
{
    public const int ActivityCapacity = 1000;

    private readonly Lock _sync = new();
    private readonly Queue<ApiActivity> _activity = new();
    private readonly Dictionary<string, ApiPlantDevice> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(PlantEndpointRun, byte), string> _ids = [];
    private readonly ApiEvents _events;
    private long _seq;
    private long _requests;

    internal ApiPlant(string source, PlantRunner runner, ApiEvents events)
    {
        Source = source;
        Runner = runner;
        _events = events;
        for (var i = 0; i < runner.Endpoints.Count; i++)
        {
            var run = runner.Endpoints[i];
            foreach (var (def, device) in run.Devices)
            {
                var id = def.Name ?? device.UnitId.ToString(CultureInfo.InvariantCulture);
                if (_devices.ContainsKey(id)) id += $"-e{i + 1}";
                _devices[id] = new ApiPlantDevice(id, i, run, def, device);
                _ids[(run, device.UnitId)] = id;
                if (device.Runtime is { } rt)
                {
                    var (r, d) = (run, id);
                    rt.Note += text => Add(r, d, device.UnitId, "note", null, null, null, [], text, Transport.MonotonicClock.NowUs);
                }
            }
        }
        runner.Activity += OnActivity;
    }

    /// <summary><c>emulation</c> or <c>simulator</c>.</summary>
    public string Source { get; }

    public PlantRunner Runner { get; }

    public IReadOnlyList<ApiPlantDevice> Devices
    {
        get { lock (_sync) return [.. _devices.Values]; }
    }

    public long Requests => Interlocked.Read(ref _requests);

    /// <summary>A device by id; <c>404</c> listing the ids when there is none.</summary>
    public ApiPlantDevice GetDevice(string id)
    {
        lock (_sync)
        {
            if (_devices.TryGetValue(id, out var d)) return d;
            throw ApiException.NotFound($"No device '{id}' in the {Source}.", $"Devices: {string.Join(", ", _devices.Keys)}.");
        }
    }

    public ApiPlantStatus Describe() => new(true, Runner.Plant.Name,
        [.. Runner.Endpoints.Select(e => new ApiPlantEndpoint(e.Name, e.Endpoint.Description, e.Endpoint.LocalEndPoint?.Port))],
        [.. Devices.Select(DescribeDevice)], Requests);

    public static ApiEmulatedDevice DescribeDevice(ApiPlantDevice d)
    {
        var rt = d.Device.Runtime;
        return new ApiEmulatedDevice(d.Id, d.Definition.Name, d.Device.UnitId, d.Endpoint.Name, d.Device.Profile.Name,
            rt is { States.Count: > 0 } ? rt.State : null, rt?.States ?? [], rt?.Points.Count ?? 0, d.Device.Replay is not null);
    }

    /// <summary>Activity entries after <paramref name="after"/>, oldest first, at most <paramref name="limit"/> (the newest ones).</summary>
    public IReadOnlyList<ApiActivity> Activity(string? device, long after, int limit)
    {
        lock (_sync)
            return [.. _activity.Where(a => a.Seq > after && (device is null || string.Equals(a.Device, device, StringComparison.OrdinalIgnoreCase))).TakeLast(limit)];
    }

    /// <summary>One line describing it for <c>GET /status</c>.</summary>
    public string Summary() =>
        $"{Source}: {Runner.Plant.Name} on {string.Join(", ", Runner.Endpoints.Select(e => e.Endpoint.Description))} ({_devices.Count} device(s))";

    private void OnActivity(PlantEndpointRun run, SimulatorActivity a)
    {
        string? id = null;
        if (a.UnitId is { } u) lock (_sync) id = _ids.GetValueOrDefault((run, u));
        if (a.Kind == ActivityKind.Request) Interlocked.Increment(ref _requests);

        string? request = null, reply = null;
        if (a.Kind == ActivityKind.Request)
        {
            var requestPdu = a.Request?.ToPdu();
            request = a.Request is not null ? FrameSummary.DescribeRequest(a.Request) : a.RequestAdu is not null ? "malformed request" : null;
            reply = a.ResponsePdu switch
            {
                null => "no reply",
                [var f, var code] when (f & FunctionCodeInfo.ExceptionFlag) != 0 => $"exception {code:X2} {(ExceptionCode)code}",
                var pdu => FrameSummary.DescribeResponse(pdu, requestPdu),
            };
            if (a.ResponsePdu is not null && a.ResponseAdu is null) reply += " (not sent)";
        }
        var kind = a.Kind switch
        {
            ActivityKind.Request => "request",
            ActivityKind.FramingError => "framingError",
            ActivityKind.Connected => "connected",
            _ => "disconnected",
        };
        Add(run, id, a.UnitId, kind, a.Link, request, reply, [.. a.Faults.Select(f => f.ToString())], a.Note, a.TimestampUs);
    }

    private void Add(PlantEndpointRun run, string? device, byte? unit, string kind, string? link, string? request, string? reply,
        IReadOnlyList<string> faults, string? note, long monotonicUs)
    {
        var us = CaptureClock.FromMonotonic(monotonicUs);
        var time = DateTime.UnixEpoch.AddTicks(us * 10);
        ApiActivity entry;
        lock (_sync)
        {
            entry = new ApiActivity(++_seq, time.ToString("O", CultureInfo.InvariantCulture), us, Source, run.Name, device, unit,
                kind, link, request, reply, faults, note);
            _activity.Enqueue(entry);
            while (_activity.Count > ActivityCapacity) _activity.Dequeue();
        }
        _events.Publish("emulation", entry, time);
    }

    public async ValueTask DisposeAsync()
    {
        Runner.Activity -= OnActivity;
        await Runner.DisposeAsync();
    }
}

/// <summary>
/// Where the API keeps one kind of plant (<see cref="ApiWorkspace.Emulation"/>, <see cref="ApiWorkspace.Simulator"/>):
/// at most one runs at a time; start and stop take turns.
/// </summary>
public sealed class ApiPlantSlot(string source, ApiEvents events) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ApiPlant? _current;

    /// <summary><c>emulation</c> or <c>simulator</c>.</summary>
    public string Source { get; } = source;

    public ApiPlant? Current => Volatile.Read(ref _current);

    /// <summary>The running plant; <c>409</c> when none runs.</summary>
    public ApiPlant Running => Current ?? throw ApiException.Conflict($"The {Source} isn't running.", $"Start it with POST /{Source}/start.");

    public ApiPlantStatus Describe() => Current?.Describe() ?? new ApiPlantStatus(false, null, [], [], 0);

    /// <summary>
    /// Starts <paramref name="plant"/> and puts <paramref name="sources"/> on every device. <c>409</c> when one
    /// already runs or a port is taken, <c>400</c> when the plant or a file it names is wrong.
    /// </summary>
    public async Task<ApiPlant> StartAsync(PlantFile plant, IReadOnlyList<SourceRule> sources, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (Current is not null)
                throw ApiException.Conflict($"The {Source} is already running.", $"Stop it first with POST /{Source}/stop.");
            PlantRunner runner;
            try { runner = await PlantRunner.StartAsync(plant); }
            catch (DeviceScriptException ex)
            {
                throw ApiException.BadRequest("A profile script can't run.",
                    ex.Message + (DeviceScripts.TrustAll ? "" : " Scripts run only when mbtb serve was started with --allow-scripts."));
            }
            catch (Exception ex) when (ex is FormatException or JsonException or FileNotFoundException or DirectoryNotFoundException or InvalidDataException or ArgumentException)
            {
                throw ApiException.BadRequest($"The {Source} can't start.", ex.Message);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or UnauthorizedAccessException or IOException)
            {
                throw ApiException.Conflict($"The {Source} can't listen.", ex.Message);
            }

            if (sources.Count > 0)
            {
                foreach (var e in runner.Endpoints)
                    foreach (var (_, device) in e.Devices)
                        foreach (var s in sources) s.ApplyTo(device.Data);
            }
            var started = new ApiPlant(Source, runner, events);
            Volatile.Write(ref _current, started);
            return started;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops the running plant; false when none ran.</summary>
    public async Task<bool> StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var current = Interlocked.Exchange(ref _current, null);
            if (current is null) return false;
            await current.DisposeAsync();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
