using System.Globalization;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Engine.Emulation;

/// <summary>A point's current value for live views.</summary>
public sealed record PointSnapshot(PointDefinition Point, string Value, string Raw);

/// <summary>
/// Runs the behaviour part of a device profile on top of a <see cref="DataStore"/>: typed and scaled
/// points, generated values, the state machine, write rules and power cycles. <see cref="SimulatedDevice"/>
/// calls it around every request; live views call <see cref="Snapshot"/>, <see cref="SetPoint"/> and
/// <see cref="ForceState"/>. Thread-safe.
/// </summary>
public sealed class DeviceRuntime : IFormulaContext
{
    private readonly object _gate = new();
    private readonly DeviceProfile _profile;
    private readonly DataStore _data;
    private readonly Func<long> _clockUs;
    private readonly Random _random = new();
    private readonly Dictionary<string, PointDefinition> _points = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(PointDefinition Point, Expression? Formula, double[]? Playback)> _generated = [];
    private readonly Dictionary<string, (double Value, long LastUs)> _walks = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(TransitionDefinition Transition, Expression? When)> _transitions = [];
    private readonly Dictionary<string, List<(string Point, Expression Formula)>> _stateSets = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(WriteRule Rule, PointDefinition Point, Expression? Condition, List<(WriteAction Action, Expression? Value)> Actions)> _rules = [];
    private long _originUs;
    private long _stateEnteredUs;
    private double _writtenValue;
    private bool _inRefresh;
    private readonly ScriptDevice? _script;

    /// <summary>
    /// Builds the runtime. A profile with a script needs the script to be trusted and to compile
    /// (<see cref="DeviceScriptException"/> otherwise); its top-level code runs here.
    /// </summary>
    public DeviceRuntime(DeviceProfile profile, DataStore data, Func<long>? clockUs = null)
    {
        var script = profile.Script is null ? null : DeviceScripts.Load(profile);
        _profile = profile;
        _data = data;
        _clockUs = clockUs ?? (() => Transport.MonotonicClock.NowUs);
        foreach (var p in profile.Points) _points[p.Name] = p;

        foreach (var p in profile.Points.Where(p => p.Source is { Kind: not PointSourceKind.Fixed }))
        {
            var s = p.Source!;
            _generated.Add((p,
                s.Kind == PointSourceKind.Formula ? Expression.Parse(s.Formula!) : null,
                s.Kind == PointSourceKind.Playback ? LoadPlayback(p, s, profile.BaseDirectory) : null));
        }

        if (profile.StateMachine is { } sm)
        {
            foreach (var t in sm.Transitions)
                _transitions.Add((t, string.IsNullOrWhiteSpace(t.When) ? null : Expression.Parse(t.When)));
            foreach (var s in sm.States)
                _stateSets[s.Name] = [.. (s.Set ?? []).Select(kv => (kv.Key, Expression.Parse(kv.Value.Text)))];
        }

        foreach (var rule in profile.OnWrite)
            _rules.Add((rule, _points[rule.Point],
                string.IsNullOrWhiteSpace(rule.Condition) ? null : Expression.Parse(rule.Condition),
                [.. rule.Actions.Select(a => (a, a.Value is { } v ? Expression.Parse(v.Text) : null))]));

        lock (_gate)
        {
            Reset(keepNonVolatile: false);
            if (script is null) return;
            var path = DeviceScripts.PathOf(profile)!;
            _script = new ScriptDevice(this, data, path);
            try
            {
                using var scope = _script.Enter();
                script(_script);
            }
            catch (Exception ex) when (ex is not DeviceScriptException)
            {
                throw new DeviceScriptException($"Script {path} failed while starting: {ex.GetType().Name}: {ex.Message}", path, inner: ex);
            }
        }
    }

    /// <summary>A runtime when the profile has anything for one to do, else null.</summary>
    public static DeviceRuntime? Create(DeviceProfile profile, DataStore data, Func<long>? clockUs = null) =>
        profile.Points.Count > 0 || profile.StateMachine is not null || profile.OnWrite.Count > 0 || profile.Script is not null
            ? new DeviceRuntime(profile, data, clockUs)
            : null;

    /// <summary>The profile's script, when it has one.</summary>
    public ScriptDevice? Script => _script;

    public IReadOnlyList<PointDefinition> Points => _profile.Points;

    public string State { get; private set; } = "";

    public IReadOnlyList<string> States => _profile.StateMachine?.States.Select(s => s.Name).ToList() ?? [];

    /// <summary>Seconds in the current state.</summary>
    public double SecondsInState => (_clockUs() - _stateEnteredUs) / 1e6;

    /// <summary>State changes, write side effects and power cycles, for activity logs.</summary>
    public event Action<string>? Note;

    public PointDefinition? FindPoint(string name) => _points.GetValueOrDefault(name);

    internal long NowUs => _clockUs();

    /// <summary>Seconds since start or the last power cycle.</summary>
    internal double Seconds => (_clockUs() - _originUs) / 1e6;

    internal void ScriptNote(string text) => RaiseNote(text);

    // ---------------- IFormulaContext ----------------

    double IFormulaContext.Point(string name) =>
        _points.TryGetValue(name, out var p) ? ReadValueCore(p) : throw new KeyNotFoundException($"No point '{name}'.");

    double IFormulaContext.Seconds => (_clockUs() - _originUs) / 1e6;
    double IFormulaContext.StateSeconds => (_clockUs() - _stateEnteredUs) / 1e6;
    double IFormulaContext.Value => _writtenValue;
    double IFormulaContext.Random() => _random.NextDouble();
    double IFormulaContext.Register(DataTable table, int address) => _data.Get(table, (ushort)address);

    // ---------------- request hooks (called by SimulatedDevice) ----------------

    /// <summary>Moves the state machine on and works out generated values. Called before every request.</summary>
    public void Refresh()
    {
        lock (_gate)
        {
            if (_inRefresh) return;
            _inRefresh = true;
            try
            {
                StepStateMachine();
                var now = _clockUs();
                foreach (var (p, formula, playback) in _generated)
                    WriteValueCore(p, Generate(p, p.Source!, formula, playback, now));
                _script?.RunUpdate(now);
            }
            finally
            {
                _inRefresh = false;
            }
        }
    }

    /// <summary>The exception every request gets in the current state, if any.</summary>
    public ExceptionCode? StateException
    {
        get
        {
            lock (_gate)
                return _profile.StateMachine?.States.FirstOrDefault(s => s.Name.Equals(State, StringComparison.OrdinalIgnoreCase))?.Exception;
        }
    }

    /// <summary>Partial access to a whole-only point.</summary>
    public ValidationError? CheckAccess(DataTable table, ushort start, int count, bool write)
    {
        foreach (var p in _profile.Points)
        {
            if (!p.WholeOnly || p.Width == 1 || !p.Overlaps(table, start, count)) continue;
            if (start > p.Address || start + count < p.Address + p.Width)
                return new(_profile.Link.PartialAccessException,
                    $"{p} must be {(write ? "written" : "read")} as a whole; the request covers only part of it.");
        }
        return null;
    }

    /// <summary>
    /// Range checks for a register write about to happen. Returns an error (exception 03) or clamps
    /// <paramref name="values"/> in place, as the point says.
    /// </summary>
    public ValidationError? FilterWrite(DataTable table, ushort start, ushort[] values)
    {
        lock (_gate)
        {
            foreach (var p in _profile.Points)
            {
                if (p.IsBit || p.Type == ValueFormat.Ascii || (p.Min is null && p.Max is null)) continue;
                if (!p.Overlaps(table, start, values.Length)) continue;
                var offset = p.Address - start;
                if (offset < 0 || offset + p.Width > values.Length) continue; // partial write: only whole values are range-checked

                var slice = values.AsSpan(offset, p.Width);
                var v = Decode(p, slice);
                var min = p.Min ?? double.NegativeInfinity;
                var max = p.Max ?? double.PositiveInfinity;
                if (v >= min && v <= max) continue;
                if (p.OutOfRange == OutOfRangeBehaviour.Reject)
                    return new(ExceptionCode.IllegalDataValue, $"{p.Name} = {Format(v)} is outside {Format(min)}–{Format(max)}{Units(p)}.");
                Encode(p, Math.Clamp(v, min, max)).CopyTo(slice);
                RaiseNote($"{p.Name}: {Format(v)} clamped to {Format(Math.Clamp(v, min, max))}.");
            }
        }
        return null;
    }

    /// <summary>Runs the write rules for points the write touched.</summary>
    public void AfterWrite(DataTable table, ushort start, int count)
    {
        lock (_gate)
        {
            foreach (var (rule, point, condition, actions) in _rules)
            {
                if (!point.Overlaps(table, start, count)) continue;
                var value = ReadValueCore(point);
                if (rule.WhenValue is { } match && Math.Abs(value - match) > 1e-9) continue;
                _writtenValue = value;
                if (condition is not null && condition.Evaluate(this) == 0)
                {
                    _writtenValue = 0;
                    continue;
                }
                foreach (var (action, formula) in actions)
                {
                    if (action.Set is { } target && formula is not null)
                        WriteValueCore(_points[target], formula.Evaluate(this));
                    if (action.Clear) WriteValueCore(point, 0);
                    if (action.State is { } state) Enter(state, $"write to {point.Name}");
                    if (action.PowerCycle) PowerCycleCore();
                }
                _writtenValue = 0;
            }

            if (_script is not null)
                foreach (var p in _profile.Points)
                    if (p.Overlaps(table, start, count))
                        _script.RunWrite(p, ReadValueCore(p));
        }
    }

    /// <summary>The script's answer to a request, or null to handle it as usual. Call after <see cref="Refresh"/>.</summary>
    public ScriptReply? ScriptRequest(ModbusRequest request, byte[] pdu)
    {
        if (_script is not { HandlesRequests: true }) return null;
        lock (_gate) return _script.RunRequest(new ScriptRequest(request, pdu));
    }

    // ---------------- live control ----------------

    public void ForceState(string state) => GoTo(state, "forced");

    internal void GoTo(string state, string why)
    {
        lock (_gate)
        {
            if (!_stateSets.ContainsKey(state)) throw new ArgumentException($"No state '{state}'.", nameof(state));
            Enter(state, why);
        }
    }

    /// <summary>Volatile points back to their start values, state machine to its initial state, clocks restart.</summary>
    public void PowerCycle()
    {
        lock (_gate) PowerCycleCore();
    }

    private void PowerCycleCore()
    {
        Reset(keepNonVolatile: true);
        RaiseNote("Power cycle: volatile values reset.");
        _script?.RunPowerCycle(_clockUs());
    }

    /// <summary>Sets a point by hand: a number in engineering units, an enum label, ON/OFF, or text for ascii points.</summary>
    public void SetPoint(string name, string text)
    {
        var p = FindPoint(name) ?? throw new ArgumentException($"No point '{name}'.", nameof(name));
        lock (_gate)
        {
            if (p.Type == ValueFormat.Ascii && !p.IsBit)
            {
                WriteText(p, text);
                return;
            }
            WriteValueCore(p, ParseValue(p, text));
        }
    }

    public double ReadValue(PointDefinition p)
    {
        lock (_gate) return ReadValueCore(p);
    }

    public void WriteValue(PointDefinition p, double value)
    {
        lock (_gate) WriteValueCore(p, value);
    }

    public IReadOnlyList<PointSnapshot> Snapshot()
    {
        lock (_gate)
            return [.. _profile.Points.Select(p => new PointSnapshot(p, Display(p), RawText(p)))];
    }

    /// <summary>The value as shown to people: scaled, with unit and enum label.</summary>
    public string Display(PointDefinition p)
    {
        lock (_gate)
        {
            if (p.IsBit) return ReadValueCore(p) != 0 ? "ON" : "OFF";
            if (p.Type == ValueFormat.Ascii) return '"' + RegisterConverter.ToAsciiString(Registers(p)).TrimEnd('\0', ' ') + '"';
            var v = ReadValueCore(p);
            var text = Format(v) + Units(p);
            if (p.Enum is { } labels && labels.TryGetValue(Format(v), out var label)) text += $" ({label})";
            if (p.Bits is { } bits)
            {
                var set = bits.Where(b => ((long)v >> b.Value & 1) != 0).Select(b => b.Key).ToList();
                if (set.Count > 0) text += $" [{string.Join(", ", set)}]";
            }
            return text;
        }
    }

    // ---------------- internals ----------------

    private void Reset(bool keepNonVolatile)
    {
        _originUs = _clockUs();
        _walks.Clear();
        foreach (var p in _profile.Points)
        {
            if (keepNonVolatile && p.NonVolatile) continue;
            if (p.Type == ValueFormat.Ascii && !p.IsBit) WriteText(p, p.Text ?? "");
            else WriteValueCore(p, p.Value ?? 0);
        }
        if (_profile.StateMachine is { } sm && sm.States.Count > 0)
            Enter(sm.Initial, keepNonVolatile ? "power cycle" : "start");
    }

    private void StepStateMachine()
    {
        if (_profile.StateMachine is null) return;
        for (var guard = 0; guard < 16; guard++)
        {
            var inState = (_clockUs() - _stateEnteredUs) / 1000.0;
            var next = _transitions.FirstOrDefault(x =>
                (x.Transition.From == "*" || x.Transition.From.Equals(State, StringComparison.OrdinalIgnoreCase))
                && !x.Transition.To.Equals(State, StringComparison.OrdinalIgnoreCase)
                && (x.Transition.AfterMs is not { } after || inState >= after)
                && (x.When is null || x.When.Evaluate(this) != 0));
            if (next.Transition is null) return;
            Enter(next.Transition.To, next.Transition.AfterMs is { } ms && next.When is null ? $"after {ms:0} ms" : next.Transition.When ?? "");
        }
    }

    private void Enter(string state, string why)
    {
        var sm = _profile.StateMachine!;
        var def = sm.States.First(s => s.Name.Equals(state, StringComparison.OrdinalIgnoreCase));
        var from = State;
        State = def.Name;
        _stateEnteredUs = _clockUs();
        if (sm.Point is { } sp)
            WriteValueCore(_points[sp], def.Value ?? sm.States.IndexOf(def));
        foreach (var (point, formula) in _stateSets[def.Name])
            WriteValueCore(_points[point], formula.Evaluate(this));
        if (from.Length > 0) RaiseNote($"State {from} → {def.Name}{(why.Length > 0 ? $" ({why})" : "")}.");
    }

    private double Generate(PointDefinition p, PointSource s, Expression? formula, double[]? playback, long nowUs)
    {
        var elapsedMs = (nowUs - _originUs) / 1000.0;
        var period = s.PeriodMs > 0 ? s.PeriodMs : 1;
        var span = s.Max - s.Min;
        switch (s.Kind)
        {
            case PointSourceKind.Counter: return s.Min + Math.Floor(elapsedMs / period) % (Math.Floor(span) + 1);
            case PointSourceKind.Ramp: return s.Min + span * (elapsedMs % period / period);
            case PointSourceKind.Sine: return s.Min + span * (0.5 + 0.5 * Math.Sin(2 * Math.PI * elapsedMs / period));
            case PointSourceKind.Random: return s.Min + span * _random.NextDouble();
            case PointSourceKind.Formula: return formula!.Evaluate(this);
            case PointSourceKind.Playback:
                return playback is { Length: > 0 } ? playback[(long)Math.Floor(elapsedMs / period) % playback.Length] : 0;
            case PointSourceKind.RandomWalk:
            {
                if (!_walks.TryGetValue(p.Name, out var walk))
                    walk = (p.Value ?? (s.Min + s.Max) / 2, nowUs);
                var periodUs = (long)(period * 1000);
                var steps = (nowUs - walk.LastUs) / periodUs;
                var v = walk.Value;
                for (var i = 0; i < Math.Min(steps, 1000); i++)
                    v = Math.Clamp(v + (_random.NextDouble() * 2 - 1) * s.Step, s.Min, s.Max);
                _walks[p.Name] = (v, walk.LastUs + steps * periodUs);
                return v;
            }
            default: return ReadValueCore(p);
        }
    }

    private ushort[] Registers(PointDefinition p) => _data.ReadRegisters(p.Table, p.Address, p.Width);

    private double ReadValueCore(PointDefinition p) =>
        p.IsBit ? _data.Get(p.Table, p.Address) : p.Type == ValueFormat.Ascii ? 0 : Decode(p, Registers(p));

    private void WriteValueCore(PointDefinition p, double value)
    {
        if (p.Type == ValueFormat.Ascii && !p.IsBit) return;
        _data.WriteRegisters(p.Table, p.Address, Encode(p, value));
    }

    private void WriteText(PointDefinition p, string text) =>
        _data.WriteRegisters(p.Table, p.Address, RegisterConverter.FromAsciiString(text, p.Width));

    private string RawText(PointDefinition p) =>
        string.Join(" ", Registers(p).Select(r => p.IsBit ? r.ToString(CultureInfo.InvariantCulture) : $"{r:X4}"));

    /// <summary>Engineering value → registers, rounding and saturating to the type's range.</summary>
    public static ushort[] Encode(PointDefinition p, double value)
    {
        if (p.IsBit) return [value != 0 ? (ushort)1 : (ushort)0];
        var raw = (value - p.Offset) / p.Scale;
        var o = p.WordOrder;
        static double Sat(double v, double lo, double hi) =>
            double.IsNaN(v) ? 0 : Math.Clamp(Math.Round(v, MidpointRounding.AwayFromZero), lo, hi);
        return p.Type switch
        {
            ValueFormat.F32 => RegisterConverter.FromSingle((float)raw, o),
            ValueFormat.F64 => RegisterConverter.FromDouble(raw, o),
            ValueFormat.S16 => [RegisterConverter.FromInt16((short)Sat(raw, short.MinValue, short.MaxValue))],
            ValueFormat.U32 => RegisterConverter.FromUInt32((uint)Sat(raw, 0, uint.MaxValue), o),
            ValueFormat.S32 => RegisterConverter.FromInt32((int)Sat(raw, int.MinValue, int.MaxValue), o),
            ValueFormat.U64 => RegisterConverter.FromUInt64((ulong)Sat(raw, 0, 1.8e19), o),
            ValueFormat.S64 => RegisterConverter.FromInt64((long)Sat(raw, -9.2e18, 9.2e18), o),
            ValueFormat.Bcd => [RegisterConverter.ToBcd((int)Sat(raw, 0, 9999))],
            ValueFormat.Ascii => throw new InvalidOperationException($"{p.Name} is text."),
            _ => [(ushort)Sat(raw, 0, ushort.MaxValue)],
        };
    }

    /// <summary>Registers → engineering value.</summary>
    public static double Decode(PointDefinition p, ReadOnlySpan<ushort> regs)
    {
        if (p.IsBit) return regs[0] != 0 ? 1 : 0;
        var o = p.WordOrder;
        double raw = p.Type switch
        {
            ValueFormat.F32 => RegisterConverter.ToSingle(regs, o),
            ValueFormat.F64 => RegisterConverter.ToDouble(regs, o),
            ValueFormat.S16 => RegisterConverter.ToInt16(regs[0]),
            ValueFormat.U32 => RegisterConverter.ToUInt32(regs, o),
            ValueFormat.S32 => RegisterConverter.ToInt32(regs, o),
            ValueFormat.U64 => RegisterConverter.ToUInt64(regs, o),
            ValueFormat.S64 => RegisterConverter.ToInt64(regs, o),
            ValueFormat.Bcd => SafeBcd(regs[0]),
            ValueFormat.Ascii => 0,
            _ => regs[0],
        };
        return raw * p.Scale + p.Offset;

        static double SafeBcd(ushort r)
        {
            try { return RegisterConverter.FromBcd(r); }
            catch (FormatException) { return double.NaN; }
        }
    }

    /// <summary>A number, an enum label, ON/OFF/true/false or 0x… hex.</summary>
    public static double ParseValue(PointDefinition p, string text)
    {
        text = text.Trim();
        if (p.Enum?.FirstOrDefault(e => e.Value.Equals(text, StringComparison.OrdinalIgnoreCase)) is { Key: { } key })
            text = key;
        switch (text.ToUpperInvariant())
        {
            case "ON" or "TRUE": return 1;
            case "OFF" or "FALSE": return 0;
        }
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ValueFormats.ParseInteger(text);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v
            : throw new FormatException($"'{text}' is not a value for {p.Name}.");
    }

    private static string Format(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    private static string Units(PointDefinition p) => string.IsNullOrEmpty(p.Unit) ? "" : " " + p.Unit;

    private void RaiseNote(string text) => Note?.Invoke(text);

    private static double[] LoadPlayback(PointDefinition p, PointSource s, string? baseDirectory)
    {
        var path = Path.IsPathRooted(s.File!) || baseDirectory is null ? s.File! : Path.Combine(baseDirectory, s.File!);
        if (!File.Exists(path)) throw new FileNotFoundException($"Playback file for {p.Name} not found: {path}", path);
        var rows = File.ReadAllLines(path)
            .Where(l => !string.IsNullOrWhiteSpace(l) && !l.TrimStart().StartsWith('#'))
            .Select(l => l.Split([',', ';', '\t']).Select(c => c.Trim()).ToArray())
            .ToList();
        if (rows.Count == 0) return [];

        var header = rows[0].Any(c => !double.TryParse(c, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) ? rows[0] : null;
        var column = s.Column switch
        {
            null when header is not null && Array.FindIndex(header, h => h.Equals(p.Name, StringComparison.OrdinalIgnoreCase)) is >= 0 and var i => i,
            null => rows[^1].Length - 1,
            _ when int.TryParse(s.Column, out var n) => n,
            _ when header is not null => Array.FindIndex(header, h => h.Equals(s.Column, StringComparison.OrdinalIgnoreCase)),
            _ => -1,
        };
        if (column < 0) throw new FormatException($"Playback file {path} has no column '{s.Column}'.");
        return [.. rows.Skip(header is null ? 0 : 1)
            .Where(r => column < r.Length)
            .Select(r => double.TryParse(r[column], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN)
            .Where(v => !double.IsNaN(v))];
    }
}
