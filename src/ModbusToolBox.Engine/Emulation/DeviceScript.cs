using System.Collections.Concurrent;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Engine.Emulation;

/// <summary>A profile's C# script can't be compiled, run or isn't trusted yet.</summary>
public sealed class DeviceScriptException(string message, string path, bool notTrusted = false, Exception? inner = null)
    : FormatException(message, inner)
{
    /// <summary>Full path of the script.</summary>
    public string Path { get; } = path;

    /// <summary>Nothing is wrong with the script; it just hasn't been allowed to run (see <see cref="DeviceScripts.Trust"/>).</summary>
    public bool NotTrusted { get; } = notTrusted;

    public DeviceScriptException WithPrefix(string where) => new($"{where}: {Message}", Path, NotTrusted, this);
}

/// <summary>Turns a script file into code that sets a device up. Implemented with Roslyn in ModbusToolBox.Scripting.</summary>
public interface IDeviceScriptCompiler
{
    /// <summary>
    /// Compiles the script (cached while the file is unchanged); throws <see cref="DeviceScriptException"/> on errors.
    /// The result runs the script's top-level code; the caller makes the device current first (<see cref="ScriptDevice.Enter"/>).
    /// </summary>
    Action<ScriptDevice> Compile(string path);
}

/// <summary>
/// The C# script hook (PLAN.md §3.3): a profile's <c>"script": "device.csx"</c> runs in-process with the
/// user's permissions, so it only runs once allowed (<c>--allow-scripts</c> on the CLI, a question in the app).
/// </summary>
public static class DeviceScripts
{
    private static readonly ConcurrentDictionary<string, bool> Trusted = new(StringComparer.OrdinalIgnoreCase);
    private static readonly AsyncLocal<bool> TrustEverything = new();

    /// <summary>Set by hosts that can compile C# (the CLI, the app, tests).</summary>
    public static IDeviceScriptCompiler? Compiler { get; set; }

    /// <summary>Every script may run, in this async flow only (the CLI's <c>--allow-scripts</c>).</summary>
    public static bool TrustAll
    {
        get => TrustEverything.Value;
        set => TrustEverything.Value = value;
    }

    /// <summary>Lets this script file run from now on, in this process.</summary>
    public static void Trust(string path) => Trusted[System.IO.Path.GetFullPath(path)] = true;

    public static bool IsTrusted(string path) => TrustAll || Trusted.ContainsKey(System.IO.Path.GetFullPath(path));

    /// <summary>Full path of the profile's script, or null when it has none. Relative paths are relative to the profile file.</summary>
    public static string? PathOf(DeviceProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Script)) return null;
        if (System.IO.Path.IsPathRooted(profile.Script)) return System.IO.Path.GetFullPath(profile.Script);
        return profile.BaseDirectory is { } dir
            ? System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, profile.Script))
            : throw new DeviceScriptException($"Profile '{profile.Name}' has script '{profile.Script}' but wasn't loaded from a file, so the path can't be resolved.", profile.Script);
    }

    /// <summary>Compiles the profile's script without running it, to report errors (profile check).</summary>
    public static void Check(DeviceProfile profile)
    {
        if (PathOf(profile) is { } path) Compile(path);
    }

    internal static Action<ScriptDevice> Load(DeviceProfile profile)
    {
        var path = PathOf(profile)!;
        if (!IsTrusted(path))
            throw new DeviceScriptException(
                $"Profile '{profile.Name}' runs the C# script {path}. Scripts run with your permissions; read it first, then allow it (--allow-scripts on the command line).",
                path, notTrusted: true);
        return Compile(path);
    }

    private static Action<ScriptDevice> Compile(string path)
    {
        if (!File.Exists(path)) throw new DeviceScriptException($"Script not found: {path}", path);
        var compiler = Compiler ?? throw new DeviceScriptException($"This program can't run C# scripts ({path}).", path);
        return compiler.Compile(path);
    }
}

/// <summary>
/// The functions a profile script calls directly (it is compiled with <c>using static</c> of this class); each
/// acts on the device whose script is running. The script's top-level code runs once when the device starts
/// (after start values and the initial state are set) and registers handlers. Everything runs under the
/// device's lock, one request at a time; keep handlers short.
/// <code>
/// OnWrite("Command", v => { if (v == 1) GoTo("Starting"); });
/// Every(1000, () => Set("Hours", Get("Hours") + 1 / 3600.0));
/// OnRequest(r => r.Function == 0x41 ? ScriptReply.Pdu(0x41, 0x00) : null);
/// </code>
/// </summary>
public static class ScriptFunctions
{
    private static ScriptDevice Device => ScriptDevice.Current;

    /// <summary>Seconds since the device started or was last power-cycled.</summary>
    public static double T => Device.T;

    /// <summary>Current state of the profile's state machine ("" without one).</summary>
    public static string State => Device.State;

    /// <summary>Seconds in the current state.</summary>
    public static double StateSeconds => Device.StateSeconds;

    /// <summary>A point's value in engineering units (ON = 1 for bits).</summary>
    public static double Get(string point) => Device.Get(point);

    /// <summary>Sets a point in engineering units; it is scaled, rounded and encoded by its type.</summary>
    public static void Set(string point, double value) => Device.Set(point, value);

    public static void Set(string point, bool on) => Device.Set(point, on);

    /// <summary>An ascii point's text.</summary>
    public static string GetText(string point) => Device.GetText(point);

    public static void SetText(string point, string text) => Device.SetText(point, text);

    public static ushort Hr(int address) => Device.Hr(address);
    public static ushort Ir(int address) => Device.Ir(address);
    public static bool Coil(int address) => Device.Coil(address);
    public static bool Di(int address) => Device.Di(address);
    public static void SetHr(int address, int value) => Device.SetHr(address, value);
    public static void SetIr(int address, int value) => Device.SetIr(address, value);
    public static void SetCoil(int address, bool on) => Device.SetCoil(address, on);
    public static void SetDi(int address, bool on) => Device.SetDi(address, on);

    /// <summary>Moves the state machine to a state, as a write rule would.</summary>
    public static void GoTo(string state) => Device.GoTo(state);

    /// <summary>Volatile points back to their start values, state machine to its initial state.</summary>
    public static void PowerCycle() => Device.PowerCycle();

    /// <summary>A line in the activity log.</summary>
    public static void Log(string text) => Device.Log(text);

    /// <summary>The device's random numbers.</summary>
    public static Random Random => Device.Random;

    /// <summary>Runs before every request, after the state machine and generated values have moved on.</summary>
    public static void OnUpdate(Action handler) => Device.OnUpdate(handler);

    /// <summary>Runs every <paramref name="periodMs"/>, checked before every request (missed runs catch up, up to 1000).</summary>
    public static void Every(double periodMs, Action handler) => Device.Every(periodMs, handler);

    /// <summary>Runs after a master writes the point, with its new value, after the profile's write rules.</summary>
    public static void OnWrite(string point, Action<double> handler) => Device.OnWrite(point, handler);

    /// <summary>
    /// Sees every request first, before the profile's own checks: return a <see cref="ScriptReply"/> to answer it
    /// (e.g. a vendor function code), or null to let the device handle it.
    /// </summary>
    public static void OnRequest(Func<ScriptRequest, ScriptReply?> handler) => Device.OnRequest(handler);

    /// <summary>Runs after a power cycle has reset the device.</summary>
    public static void OnPowerCycle(Action handler) => Device.OnPowerCycle(handler);
}

/// <summary>A device's script: the handlers it registered, and what <see cref="ScriptFunctions"/> act on.</summary>
public sealed class ScriptDevice
{
    [ThreadStatic] private static ScriptDevice? _current;

    /// <summary>The device whose script code is running on this thread.</summary>
    internal static ScriptDevice Current => _current ?? throw new InvalidOperationException(
        "Script functions work only while the device runs the script: in its top-level code and its handlers, not on other threads.");

    /// <summary>Makes this the device script functions act on, until disposed.</summary>
    internal Scope Enter()
    {
        var previous = _current;
        _current = this;
        return new Scope(previous);
    }

    internal readonly struct Scope(ScriptDevice? previous) : IDisposable
    {
        public void Dispose() => _current = previous;
    }

    private readonly DeviceRuntime _runtime;
    private readonly DataStore _data;
    private readonly List<Action> _updates = [];
    private readonly List<(string Point, Action<double> Handler)> _writes = [];
    private readonly List<Func<ScriptRequest, ScriptReply?>> _requests = [];
    private readonly List<Action> _powerCycles = [];
    private readonly List<Timer> _timers = [];

    internal ScriptDevice(DeviceRuntime runtime, DataStore data, string path)
    {
        _runtime = runtime;
        _data = data;
        ScriptPath = path;
    }

    private sealed class Timer(double periodMs, Action handler, long dueUs)
    {
        public double PeriodMs { get; } = periodMs;
        public Action Handler { get; } = handler;
        public long DueUs { get; set; } = dueUs;
    }

    /// <summary>The script file.</summary>
    public string ScriptPath { get; }

    // ---------------- values ----------------

    /// <summary>Seconds since the device started or was last power-cycled.</summary>
    public double T => _runtime.Seconds;

    /// <summary>Current state of the profile's state machine ("" without one).</summary>
    public string State => _runtime.State;

    /// <summary>Seconds in the current state.</summary>
    public double StateSeconds => _runtime.SecondsInState;

    /// <summary>A point's value in engineering units (ON = 1 for bits).</summary>
    public double Get(string point) => _runtime.ReadValue(Point(point));

    /// <summary>Sets a point in engineering units; it is scaled, rounded and encoded by its type.</summary>
    public void Set(string point, double value) => _runtime.WriteValue(Point(point), value);

    public void Set(string point, bool on) => Set(point, on ? 1 : 0);

    /// <summary>An ascii point's text.</summary>
    public string GetText(string point)
    {
        var p = Point(point);
        return RegisterConverter.ToAsciiString(_data.ReadRegisters(p.Table, p.Address, p.Width)).TrimEnd('\0', ' ');
    }

    public void SetText(string point, string text) => _runtime.SetPoint(Point(point).Name, text);

    public ushort Hr(int address) => _data.Get(DataTable.HoldingRegisters, Address(address));
    public ushort Ir(int address) => _data.Get(DataTable.InputRegisters, Address(address));
    public bool Coil(int address) => _data.Get(DataTable.Coils, Address(address)) != 0;
    public bool Di(int address) => _data.Get(DataTable.DiscreteInputs, Address(address)) != 0;
    public void SetHr(int address, int value) => _data.Set(DataTable.HoldingRegisters, Address(address), (ushort)value);
    public void SetIr(int address, int value) => _data.Set(DataTable.InputRegisters, Address(address), (ushort)value);
    public void SetCoil(int address, bool on) => _data.Set(DataTable.Coils, Address(address), on ? (ushort)1 : (ushort)0);
    public void SetDi(int address, bool on) => _data.Set(DataTable.DiscreteInputs, Address(address), on ? (ushort)1 : (ushort)0);

    /// <summary>Moves the state machine to a state, as a write rule would.</summary>
    public void GoTo(string state) => _runtime.GoTo(state, "script");

    /// <summary>Volatile points back to their start values, state machine to its initial state.</summary>
    public void PowerCycle() => _runtime.PowerCycle();

    /// <summary>A line in the activity log.</summary>
    public void Log(string text) => _runtime.ScriptNote(text);

    public Random Random { get; } = new();

    // ---------------- handlers ----------------

    /// <summary>Runs before every request, after the state machine and generated values have moved on.</summary>
    public void OnUpdate(Action handler) => _updates.Add(handler);

    /// <summary>Runs every <paramref name="periodMs"/>, checked before every request (missed runs catch up, up to 1000).</summary>
    public void Every(double periodMs, Action handler)
    {
        if (periodMs <= 0) throw new ArgumentOutOfRangeException(nameof(periodMs), "The period must be above 0 ms.");
        _timers.Add(new Timer(periodMs, handler, _runtime.NowUs + (long)(periodMs * 1000)));
    }

    /// <summary>Runs after a master writes the point, with its new value, after the profile's write rules.</summary>
    public void OnWrite(string point, Action<double> handler)
    {
        Point(point);
        _writes.Add((point, handler));
    }

    /// <summary>
    /// Sees every request first, before the profile's own checks: return a <see cref="ScriptReply"/> to answer it
    /// (e.g. a vendor function code), or null to let the device handle it.
    /// </summary>
    public void OnRequest(Func<ScriptRequest, ScriptReply?> handler) => _requests.Add(handler);

    /// <summary>Runs after a power cycle has reset the device.</summary>
    public void OnPowerCycle(Action handler) => _powerCycles.Add(handler);

    // ---------------- called by DeviceRuntime ----------------

    internal bool HandlesRequests => _requests.Count > 0;

    internal void RunUpdate(long nowUs)
    {
        using var scope = Enter();
        foreach (var t in _timers)
        {
            for (var i = 0; nowUs >= t.DueUs; i++)
            {
                if (i == 1000)
                {
                    t.DueUs = nowUs + (long)(t.PeriodMs * 1000);
                    break;
                }
                t.DueUs += (long)(t.PeriodMs * 1000);
                Guard("Every", t.Handler);
            }
        }
        foreach (var u in _updates) Guard("OnUpdate", u);
    }

    internal void RunWrite(PointDefinition point, double value)
    {
        using var scope = Enter();
        foreach (var (name, handler) in _writes)
            if (name.Equals(point.Name, StringComparison.OrdinalIgnoreCase))
                Guard($"OnWrite({point.Name})", () => handler(value));
    }

    internal ScriptReply? RunRequest(ScriptRequest request)
    {
        using var scope = Enter();
        foreach (var handler in _requests)
        {
            try
            {
                if (handler(request) is { } reply) return reply;
            }
            catch (Exception ex)
            {
                Failed("OnRequest", ex);
                return ScriptReply.Exception(ExceptionCode.ServerDeviceFailure);
            }
        }
        return null;
    }

    internal void RunPowerCycle(long nowUs)
    {
        using var scope = Enter();
        foreach (var t in _timers) t.DueUs = nowUs + (long)(t.PeriodMs * 1000);
        foreach (var p in _powerCycles) Guard("OnPowerCycle", p);
    }

    private void Guard(string where, Action action)
    {
        try { action(); }
        catch (Exception ex) { Failed(where, ex); }
    }

    private void Failed(string where, Exception ex) =>
        _runtime.ScriptNote($"Script error in {where}: {ex.GetType().Name}: {ex.Message}");

    private PointDefinition Point(string name) =>
        _runtime.FindPoint(name) ?? throw new ArgumentException($"No point '{name}'.", nameof(name));

    private static ushort Address(int address) =>
        address is >= 0 and <= 0xFFFF ? (ushort)address : throw new ArgumentOutOfRangeException(nameof(address), $"{address} isn't an address 0–65535.");
}

/// <summary>A request as a script sees it.</summary>
public sealed class ScriptRequest
{
    internal ScriptRequest(ModbusRequest request, byte[] pdu)
    {
        Request = request;
        Pdu = pdu;
        Function = pdu[0];
        switch (request)
        {
            case ReadBitsRequest r:
                (Table, Address, Count) = (r.Function == FunctionCode.ReadCoils ? DataTable.Coils : DataTable.DiscreteInputs, r.StartAddress, r.Quantity);
                break;
            case ReadRegistersRequest r:
                (Table, Address, Count) = (r.Function == FunctionCode.ReadHoldingRegisters ? DataTable.HoldingRegisters : DataTable.InputRegisters, r.StartAddress, r.Quantity);
                break;
            case WriteSingleCoilRequest w:
                (Table, Address, Count, IsWrite, Values) = (DataTable.Coils, w.Address, 1, true, [w.Value ? (ushort)1 : (ushort)0]);
                break;
            case WriteSingleRegisterRequest w:
                (Table, Address, Count, IsWrite, Values) = (DataTable.HoldingRegisters, w.Address, 1, true, [w.Value]);
                break;
            case WriteMultipleCoilsRequest w:
                (Table, Address, Count, IsWrite, Values) = (DataTable.Coils, w.StartAddress, w.Values.Length, true, [.. w.Values.Select(b => b ? (ushort)1 : (ushort)0)]);
                break;
            case WriteMultipleRegistersRequest w:
                (Table, Address, Count, IsWrite, Values) = (DataTable.HoldingRegisters, w.StartAddress, w.Values.Length, true, w.Values);
                break;
            case MaskWriteRegisterRequest m:
                (Table, Address, Count, IsWrite) = (DataTable.HoldingRegisters, m.Address, 1, true);
                break;
            case ReadWriteMultipleRegistersRequest rw:
                (Table, Address, Count, IsWrite, Values) = (DataTable.HoldingRegisters, rw.WriteStartAddress, rw.WriteValues.Length, true, rw.WriteValues);
                break;
        }
    }

    /// <summary>The decoded request (RawRequest for function codes the tool doesn't know).</summary>
    public ModbusRequest Request { get; }

    /// <summary>The request PDU: function code, then data.</summary>
    public byte[] Pdu { get; }

    public byte Function { get; }

    /// <summary>The PDU after the function code.</summary>
    public ReadOnlySpan<byte> Data => Pdu.AsSpan(1);

    /// <summary>Table, start address and quantity of reads and writes; null/0 for other requests. FC 23 shows its write part.</summary>
    public DataTable? Table { get; }
    public int Address { get; }
    public int Count { get; }
    public bool IsWrite { get; }

    /// <summary>Values written (bits as 0/1), or empty.</summary>
    public ushort[] Values { get; } = [];

    public override string ToString() => Table is { } t ? $"FC {Function:X2} {t} {Address}+{Count}" : $"FC {Function:X2}";
}

/// <summary>A script's answer to a request.</summary>
public sealed record ScriptReply
{
    private ScriptReply(byte[]? pdu, ExceptionCode? exception)
    {
        ResponsePdu = pdu;
        ExceptionCode = exception;
    }

    /// <summary>Reply PDU (function code first), or null with no exception for no reply.</summary>
    public byte[]? ResponsePdu { get; }
    public ExceptionCode? ExceptionCode { get; }

    /// <summary>Answer with an exception, e.g. ExceptionCode.ServerDeviceBusy.</summary>
    public static ScriptReply Exception(ExceptionCode code) => new(null, code);

    public static ScriptReply Exception(byte code) => new(null, (ExceptionCode)code);

    /// <summary>Answer with this PDU: function code, then data.</summary>
    public static ScriptReply Pdu(params byte[] pdu) =>
        pdu.Length is >= 1 and <= ModbusLimits.MaxPduLength ? new(pdu, null) : throw new ArgumentException($"A reply PDU is 1–{ModbusLimits.MaxPduLength} bytes.", nameof(pdu));

    /// <summary>Don't answer (the master times out).</summary>
    public static ScriptReply None { get; } = new(null, null);
}
