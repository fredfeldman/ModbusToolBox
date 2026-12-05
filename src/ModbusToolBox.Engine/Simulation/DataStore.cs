using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Simulation;

/// <summary>
/// The four data tables of one simulated device, plus which addresses exist and how they may be
/// accessed. Protocol access goes through <see cref="Check"/>; the Get/Set methods are for live
/// editing and ignore access rules. Thread-safe: every member locks <see cref="SyncRoot"/>.
/// </summary>
public sealed class DataStore
{
    private const byte Undefined = 0;
    private const int MaxFormulaDepth = 32;
    private readonly bool[] _coils = new bool[0x10000];
    private readonly bool[] _discrete = new bool[0x10000];
    private readonly ushort[] _holding = new ushort[0x10000];
    private readonly ushort[] _input = new ushort[0x10000];

    // Per address: 0 = not in the map, otherwise (byte)PointAccess + 1.
    private readonly byte[][] _access = [new byte[0x10000], new byte[0x10000], new byte[0x10000], new byte[0x10000]];
    private readonly Dictionary<(DataTable, ushort), ValueSource> _sources = [];
    private readonly Dictionary<string, Emulation.Expression> _formulas = new(StringComparer.Ordinal);
    private readonly HashSet<(DataTable, ushort)> _evaluating = [];
    private readonly Func<long> _clockUs;
    private readonly long _originUs;
    private readonly Random _random = new();

    public object SyncRoot { get; } = new();

    public DataStore(IEnumerable<RegisterBlock> blocks, Func<long>? clockUs = null)
    {
        _clockUs = clockUs ?? (() => Transport.MonotonicClock.NowUs);
        _originUs = _clockUs();
        foreach (var b in blocks)
        {
            var access = (byte)((byte)b.Access + 1);
            for (var i = 0; i < b.Count; i++)
            {
                var a = (ushort)(b.Start + i);
                _access[(int)b.Table][a] = access;
                if (b.Source is { Kind: not ValueSourceKind.Fixed } s)
                {
                    Compile(s);
                    _sources[(b.Table, a)] = s;
                }
            }
            if (b.Values is { } values)
                for (var i = 0; i < Math.Min(values.Length, b.Count); i++)
                    Set(b.Table, (ushort)(b.Start + i), values[i]);
        }
    }

    /// <summary>
    /// The check a server makes before touching a range: every address must be in the map (else 02),
    /// and readable or writable as asked (else 02 for reads, <paramref name="readOnlyException"/> for writes).
    /// </summary>
    public ValidationError? Check(DataTable table, ushort start, int count, bool write, ExceptionCode readOnlyException = ExceptionCode.IllegalDataAddress)
    {
        var map = _access[(int)table];
        for (var i = 0; i < count; i++)
        {
            var a = start + i;
            if (a > 0xFFFF || map[a] == Undefined)
                return new(ExceptionCode.IllegalDataAddress, $"{table} address {a} is not in the device's map.");
            var access = (PointAccess)(map[a] - 1);
            if (write && access == PointAccess.ReadOnly)
                return new(readOnlyException, $"{table} address {a} is read-only.");
            if (!write && access == PointAccess.WriteOnly)
                return new(ExceptionCode.IllegalDataAddress, $"{table} address {a} is write-only.");
        }
        return null;
    }

    public bool Exists(DataTable table, ushort address) => _access[(int)table][address] != Undefined;

    public ushort[] ReadRegisters(DataTable table, ushort start, int count)
    {
        lock (SyncRoot)
        {
            var result = new ushort[count];
            for (var i = 0; i < count; i++) result[i] = Get(table, (ushort)(start + i));
            return result;
        }
    }

    public bool[] ReadBits(DataTable table, ushort start, int count)
    {
        lock (SyncRoot)
        {
            var result = new bool[count];
            for (var i = 0; i < count; i++) result[i] = Get(table, (ushort)(start + i)) != 0;
            return result;
        }
    }

    public void WriteRegisters(DataTable table, ushort start, ReadOnlySpan<ushort> values)
    {
        lock (SyncRoot)
            for (var i = 0; i < values.Length; i++) Set(table, (ushort)(start + i), values[i]);
    }

    public void WriteBits(DataTable table, ushort start, ReadOnlySpan<bool> values)
    {
        lock (SyncRoot)
            for (var i = 0; i < values.Length; i++) Set(table, (ushort)(start + i), values[i] ? (ushort)1 : (ushort)0);
    }

    /// <summary>
    /// Current value of one point (bits as 0/1), with any value source applied. A formula that reads its own
    /// address, directly or through other formulas, sees the stored value there instead of going round again.
    /// </summary>
    public ushort Get(DataTable table, ushort address)
    {
        lock (SyncRoot)
        {
            // Formulas that read formulas: at most MaxFormulaDepth deep, so a long chain can't overflow the stack.
            if (_sources.TryGetValue((table, address), out var source) && _evaluating.Count < MaxFormulaDepth && _evaluating.Add((table, address)))
            {
                try
                {
                    var v = Evaluate(source, table, address);
                    if (table is DataTable.Coils or DataTable.DiscreteInputs) v = v != 0 ? (ushort)1 : (ushort)0;
                    return v;
                }
                finally
                {
                    _evaluating.Remove((table, address));
                }
            }
            return Stored(table, address);
        }
    }

    private ushort Stored(DataTable table, ushort address) => table switch
    {
        DataTable.Coils => _coils[address] ? (ushort)1 : (ushort)0,
        DataTable.DiscreteInputs => _discrete[address] ? (ushort)1 : (ushort)0,
        DataTable.HoldingRegisters => _holding[address],
        _ => _input[address],
    };

    /// <summary>The value source on one address, or null.</summary>
    public ValueSource? GetSource(DataTable table, ushort address)
    {
        lock (SyncRoot) return _sources.GetValueOrDefault((table, address));
    }

    /// <summary>Sets one point (bits: non-zero is ON). A value source on the point still overrides reads.</summary>
    public void Set(DataTable table, ushort address, ushort value)
    {
        lock (SyncRoot)
        {
            switch (table)
            {
                case DataTable.Coils: _coils[address] = value != 0; break;
                case DataTable.DiscreteInputs: _discrete[address] = value != 0; break;
                case DataTable.HoldingRegisters: _holding[address] = value; break;
                default: _input[address] = value; break;
            }
        }
    }

    /// <summary>
    /// Attaches a value source to a point, or removes it with null. A formula that doesn't parse throws
    /// <see cref="FormatException"/>.
    /// </summary>
    public void SetSource(DataTable table, ushort address, ValueSource? source)
    {
        lock (SyncRoot)
        {
            if (source is null or { Kind: ValueSourceKind.Fixed }) _sources.Remove((table, address));
            else
            {
                Compile(source);
                _sources[(table, address)] = source;
            }
        }
    }

    private Emulation.Expression? Compile(ValueSource s)
    {
        if (s.Kind != ValueSourceKind.Formula) return null;
        var text = s.Formula ?? "";
        lock (SyncRoot)
        {
            if (!_formulas.TryGetValue(text, out var expr)) _formulas[text] = expr = Emulation.Expression.Parse(text);
            return expr;
        }
    }

    private ushort Evaluate(ValueSource s, DataTable table, ushort address)
    {
        var elapsedMs = (_clockUs() - _originUs) / 1000.0;
        var period = s.PeriodMs > 0 ? s.PeriodMs : 1;
        var span = s.Max - s.Min;
        var value = s.Kind switch
        {
            ValueSourceKind.Counter => s.Min + Math.Floor(elapsedMs / period) % (Math.Floor(span) + 1),
            ValueSourceKind.Ramp => s.Min + span * (elapsedMs % period / period),
            ValueSourceKind.Sine => s.Min + span * (0.5 + 0.5 * Math.Sin(2 * Math.PI * elapsedMs / period)),
            ValueSourceKind.Random => s.Min + span * _random.NextDouble(),
            ValueSourceKind.Formula => EvaluateFormula(s, table, address, elapsedMs),
            _ => s.Min,
        };
        // A formula with no number to give (0/0, an address out of range) leaves the stored value.
        if (double.IsNaN(value) || double.IsInfinity(value)) return Stored(table, address);
        return unchecked((ushort)(long)Math.Round(Math.Clamp(value, long.MinValue / 2.0, long.MaxValue / 2.0)));
    }

    private double EvaluateFormula(ValueSource s, DataTable table, ushort address, double elapsedMs)
    {
        try
        {
            return Compile(s)!.Evaluate(new FormulaContext(this, Stored(table, address), elapsedMs / 1000));
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return double.NaN;
        }
    }

    /// <summary>What a value-source formula sees: t, value (the stored value), other addresses, rand().</summary>
    private sealed class FormulaContext(DataStore store, ushort stored, double seconds) : Emulation.IFormulaContext
    {
        public double Point(string name) => throw new KeyNotFoundException($"No point '{name}' in the simulator; use hr(n), ir(n), coil(n) or di(n).");
        public string State => "";
        public double Seconds => seconds;
        public double StateSeconds => seconds;
        public double Value => stored;
        public double Random() => store._random.NextDouble();
        public double Register(DataTable table, int address) => store.Get(table, (ushort)address);
    }
}
