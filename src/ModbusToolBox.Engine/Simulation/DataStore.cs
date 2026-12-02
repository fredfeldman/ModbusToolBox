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
    private readonly bool[] _coils = new bool[0x10000];
    private readonly bool[] _discrete = new bool[0x10000];
    private readonly ushort[] _holding = new ushort[0x10000];
    private readonly ushort[] _input = new ushort[0x10000];

    // Per address: 0 = not in the map, otherwise (byte)PointAccess + 1.
    private readonly byte[][] _access = [new byte[0x10000], new byte[0x10000], new byte[0x10000], new byte[0x10000]];
    private readonly Dictionary<(DataTable, ushort), ValueSource> _sources = [];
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
                if (b.Source is { Kind: not ValueSourceKind.Fixed } s) _sources[(b.Table, a)] = s;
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

    /// <summary>Current value of one point (bits as 0/1), with any value source applied.</summary>
    public ushort Get(DataTable table, ushort address)
    {
        lock (SyncRoot)
        {
            if (_sources.TryGetValue((table, address), out var source))
            {
                var v = Evaluate(source);
                if (table is DataTable.Coils or DataTable.DiscreteInputs) v = v != 0 ? (ushort)1 : (ushort)0;
                return v;
            }
            return table switch
            {
                DataTable.Coils => _coils[address] ? (ushort)1 : (ushort)0,
                DataTable.DiscreteInputs => _discrete[address] ? (ushort)1 : (ushort)0,
                DataTable.HoldingRegisters => _holding[address],
                _ => _input[address],
            };
        }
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

    /// <summary>Attaches a value source to a point, or removes it with null.</summary>
    public void SetSource(DataTable table, ushort address, ValueSource? source)
    {
        lock (SyncRoot)
        {
            if (source is null or { Kind: ValueSourceKind.Fixed }) _sources.Remove((table, address));
            else _sources[(table, address)] = source;
        }
    }

    private ushort Evaluate(ValueSource s)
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
            _ => s.Min,
        };
        return unchecked((ushort)(long)Math.Round(value));
    }
}
