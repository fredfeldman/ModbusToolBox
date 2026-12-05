using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Engine.Testing;

/// <summary>
/// A test sequence file (PLAN.md §3.8): steps of request → expected reply, value, exception or time
/// limit, with variables and loops. Points can be named from a device profile, so the same profile
/// that emulates a device also tests the real one.
/// </summary>
public sealed record TestSequence
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>Optional reference to the JSON Schema, for editors.</summary>
    [JsonPropertyName("$schema")] public string? Schema { get; init; }

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string Name { get; init; } = "Test sequence";
    public string? Description { get; init; }

    /// <summary>A device profile whose point names the steps may use: a library id or a file path relative to the sequence.</summary>
    public string? Profile { get; init; }

    /// <summary>Default slave address / Unit ID for every step.</summary>
    public byte Unit { get; init; } = 1;

    /// <summary>Response timeout in ms; the link's own setting when absent.</summary>
    public int? TimeoutMs { get; init; }

    /// <summary>Stop at the first failed step instead of running the rest.</summary>
    public bool StopOnFailure { get; init; }

    /// <summary>Starting values of variables. Steps read them in formulas and change them with "set" and "save".</summary>
    public Dictionary<string, double> Variables { get; init; } = [];

    public List<TestStep> Steps { get; init; } = [];

    /// <summary>The folder of the file it was loaded from, for relative profile paths.</summary>
    [JsonIgnore] public string? BaseDirectory { get; init; }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase), new TargetSpecConverter() },
    };

    /// <summary>Parses and checks a sequence. Throws <see cref="FormatException"/> listing every problem.</summary>
    public static TestSequence FromJson(string json, string? baseDirectory = null)
    {
        TestSequence seq;
        try
        {
            seq = (JsonSerializer.Deserialize<TestSequence>(json, JsonOptions) ?? throw new FormatException("The sequence file is empty.")) with { BaseDirectory = baseDirectory };
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Bad test sequence: {ex.Message}", ex);
        }
        var problems = seq.Validate();
        if (problems.Count > 0) throw new FormatException("Bad test sequence:\n  " + string.Join("\n  ", problems));
        return seq;
    }

    public static TestSequence Load(string path) =>
        FromJson(File.ReadAllText(path), Path.GetDirectoryName(Path.GetFullPath(path)));

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>The profile named by <see cref="Profile"/>, or null.</summary>
    public DeviceProfile? LoadProfile() => Profile is null ? null : ProfileLibrary.Resolve(Profile, BaseDirectory);

    /// <summary>Problems that stop the sequence from running: steps with no action or two, writes to read-only tables, bad formulas, unknown points.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (SchemaVersion > CurrentSchemaVersion) problems.Add($"schemaVersion {SchemaVersion} is newer than this tool understands ({CurrentSchemaVersion}).");
        DeviceProfile? profile = null;
        if (Profile is not null)
        {
            try { profile = LoadProfile(); }
            catch (Exception ex) when (ex is IOException or FormatException or JsonException or ArgumentException) { problems.Add($"profile: {ex.Message}"); }
        }
        if (Steps.Count == 0) problems.Add("The sequence has no steps.");
        Check(Steps, "steps");
        return problems;

        void Check(List<TestStep> steps, string path)
        {
            for (var i = 0; i < steps.Count; i++)
            {
                var s = steps[i];
                var where = $"{path}[{i}]{(s.Name is null ? "" : $" ({s.Name})")}";
                var actions = new object?[] { s.Read, s.Write, s.Raw, s.DelayMs, s.Repeat, s.Set, s.Log }.Count(a => a is not null);
                if (actions != 1)
                {
                    problems.Add($"{where}: needs exactly one of read, write, raw, delayMs, repeat, set or log (has {actions}).");
                    continue;
                }
                foreach (var f in s.Formulas())
                    if (!Expression.TryParse(f.Text, out var expr, out var err)) problems.Add($"{where}: formula '{f.Text}': {err}");
                    else if (expr!.ReadsRegisters) problems.Add($"{where}: formula '{f.Text}': hr(), ir(), coil() and di() only work in device profiles; read the value in a step and 'save' it.");
                if (s.Read is { } r) CheckTarget(r, where, write: false);
                if (s.Write is { } w)
                {
                    CheckTarget(w, where, write: true);
                    var given = new object?[] { s.Value, s.Values, s.Registers, s.Text }.Count(v => v is not null);
                    if (given != 1) problems.Add($"{where}: a write needs exactly one of value, values, registers or text.");
                }
                if (s.Raw is { } raw)
                {
                    if (!TryHex(raw, out var pdu)) problems.Add($"{where}: raw '{raw}' isn't hex.");
                    else if (pdu.Length == 0) problems.Add($"{where}: raw needs at least the function code.");
                }
                if (s.Expect?.Pdu is { } ep && !TryHex(ep, out _)) problems.Add($"{where}: expect.pdu '{ep}' isn't hex.");
                if (s.Expect is { } e && e.NoReply && e.Exception is not null) problems.Add($"{where}: expect can't be both noReply and an exception.");
                if (s.Repeat is { } n)
                {
                    if (n < 1) problems.Add($"{where}: repeat must be at least 1.");
                    if (s.Steps is null or { Count: 0 }) problems.Add($"{where}: repeat needs steps.");
                    else Check(s.Steps, where + ".steps");
                }
                else if (s.Steps is not null) problems.Add($"{where}: steps belong only inside a repeat.");
                if (s.DelayMs is < 0) problems.Add($"{where}: delayMs can't be negative.");
                if (s.WaitMs is < 0 || s.EveryMs < 1) problems.Add($"{where}: waitMs/everyMs out of range.");
            }
        }

        void CheckTarget(TargetSpec t, string where, bool write)
        {
            if (t.Point is { } name)
            {
                if (profile is null)
                {
                    if (Profile is null) problems.Add($"{where}: point '{name}' needs a profile in the sequence.");
                    return;
                }
                var p = profile.Points.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (p is null) problems.Add($"{where}: the profile has no point '{name}'.");
                else if (write && p.Table is DataTable.InputRegisters or DataTable.DiscreteInputs) problems.Add($"{where}: {p.Name} is in {p.Table}, which can't be written.");
                return;
            }
            if (write && t.Table is DataTable.InputRegisters or DataTable.DiscreteInputs) problems.Add($"{where}: {t.Table} can't be written.");
            if (t.Count is < 1) problems.Add($"{where}: count must be at least 1.");
        }
    }

    internal static bool TryHex(string text, out byte[] bytes)
    {
        var clean = new string(text.Where(c => !char.IsWhiteSpace(c) && c != '-' && c != ':').ToArray());
        if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) clean = clean[2..];
        try
        {
            bytes = clean.Length % 2 == 0 ? Convert.FromHexString(clean) : [];
            return clean.Length % 2 == 0;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }
}

/// <summary>
/// One step. Exactly one action: <c>read</c>, <c>write</c>, <c>raw</c>, <c>delayMs</c>, <c>repeat</c>
/// (with <c>steps</c>), <c>set</c> or <c>log</c>.
/// </summary>
public sealed record TestStep
{
    public string? Name { get; init; }

    /// <summary>A point name from the profile, or <c>{ "table": "holding", "address": 10, "count": 2, "type": "f32" }</c>.</summary>
    public TargetSpec? Read { get; init; }
    public TargetSpec? Write { get; init; }

    /// <summary>A request PDU in hex, function code first, e.g. <c>"08 0000 A537"</c>.</summary>
    public string? Raw { get; init; }

    public int? DelayMs { get; init; }

    /// <summary>Run <see cref="Steps"/> this many times; the variable <c>i</c> counts from 1.</summary>
    public int? Repeat { get; init; }
    public List<TestStep>? Steps { get; init; }

    /// <summary>Variables to set, each from a formula.</summary>
    public Dictionary<string, Formula>? Set { get; init; }

    /// <summary>A note for the report.</summary>
    public string? Log { get; init; }

    // ---- write data ----
    /// <summary>An engineering value to write (scaled and encoded by the target's type).</summary>
    public Formula? Value { get; init; }

    /// <summary>Several engineering values written to consecutive points of the target's type.</summary>
    public List<Formula>? Values { get; init; }

    /// <summary>Raw register (or 0/1 coil) values.</summary>
    public List<int>? Registers { get; init; }

    /// <summary>Text for an ascii target.</summary>
    public string? Text { get; init; }

    /// <summary>Force FC 16 / FC 15 even for a single register or coil.</summary>
    public bool Multiple { get; init; }

    // ---- checks ----
    public ExpectSpec? Expect { get; init; }

    /// <summary>Fail when the reply takes longer than this.</summary>
    public int? MaxMs { get; init; }

    /// <summary>Keep repeating the request until the expectation holds, for up to this long (e.g. waiting for a drive to reach speed).</summary>
    public int? WaitMs { get; init; }

    /// <summary>Interval between repeats while waiting.</summary>
    public int EveryMs { get; init; } = 200;

    /// <summary>Slave address / Unit ID for this step; the sequence's when absent.</summary>
    public byte? Unit { get; init; }

    /// <summary>Store the (first) value read in this variable.</summary>
    public string? Save { get; init; }

    internal IEnumerable<Formula> Formulas()
    {
        if (Value is { } v) yield return v;
        foreach (var f in Values ?? []) yield return f;
        foreach (var f in Set?.Values ?? (IEnumerable<Formula>)[]) yield return f;
        if (Expect?.Value is { } ev) yield return ev;
        if (Expect?.Min is { } mn) yield return mn;
        if (Expect?.Max is { } mx) yield return mx;
    }
}

/// <summary>What to read or write: a profile point, or a table address with a type.</summary>
public sealed record TargetSpec
{
    public string? Point { get; init; }
    public DataTable Table { get; init; } = DataTable.HoldingRegisters;
    public ushort Address { get; init; }

    /// <summary>How many values of <see cref="Type"/> (registers for ascii, bits for coils).</summary>
    public int? Count { get; init; }
    public ValueFormat Type { get; init; } = ValueFormat.U16;
    public string Order { get; init; } = "abcd";
    public double Scale { get; init; } = 1;
    public double Offset { get; init; }

    public override string ToString() => Point ?? $"{TestSequenceRunner.TableName(Table)} {Address}" +
        (Count is > 1 ? $"×{Count}" : "") + (Type != ValueFormat.U16 && Table is DataTable.HoldingRegisters or DataTable.InputRegisters ? $" {ValueFormats.Name(Type)}" : "");
}

/// <summary>What a reply must look like. With nothing set, any normal reply passes.</summary>
public sealed record ExpectSpec
{
    /// <summary>The (first) value read equals this, within <see cref="Tolerance"/>.</summary>
    public Formula? Value { get; init; }
    public double Tolerance { get; init; }
    public Formula? Min { get; init; }
    public Formula? Max { get; init; }

    /// <summary>The raw registers (or 0/1 bits) read, exactly.</summary>
    public List<int>? Registers { get; init; }

    /// <summary>The text read from an ascii target (trailing NULs and spaces ignored).</summary>
    public string? Text { get; init; }

    /// <summary>An exception response with this code [MB-AP] §7.</summary>
    public int? Exception { get; init; }

    /// <summary>No reply at all (e.g. broadcast, or a device that must stay silent).</summary>
    public bool NoReply { get; init; }

    /// <summary>The reply PDU in hex, for raw steps.</summary>
    public string? Pdu { get; init; }
}

/// <summary>Reads a target as a point name (string) or as an object with table/address/count/type/order/scale/offset.</summary>
internal sealed class TargetSpecConverter : JsonConverter<TargetSpec>
{
    public override TargetSpec Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return new TargetSpec { Point = reader.GetString() };
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("read/write must be a point name or an object.");
        using var doc = JsonDocument.ParseValue(ref reader);
        var t = new TargetSpec();
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            t = p.Name.ToLowerInvariant() switch
            {
                "point" => t with { Point = p.Value.GetString() },
                "table" => t with { Table = ParseTable(p.Value.GetString() ?? "") },
                "address" => t with { Address = p.Value.ValueKind == JsonValueKind.String ? ParseAddress(p.Value.GetString()!) : p.Value.GetUInt16() },
                "count" => t with { Count = p.Value.GetInt32() },
                "type" => t with { Type = ParseType(p.Value.GetString() ?? "") },
                "order" => t with { Order = ParseOrder(p.Value.GetString() ?? "") },
                "scale" => t with { Scale = p.Value.GetDouble() },
                "offset" => t with { Offset = p.Value.GetDouble() },
                _ => throw new JsonException($"Unknown target property '{p.Name}'. Use point, table, address, count, type, order, scale or offset."),
            };
        }
        return t;
    }

    public override void Write(Utf8JsonWriter writer, TargetSpec value, JsonSerializerOptions options)
    {
        if (value.Point is { } p)
        {
            writer.WriteStringValue(p);
            return;
        }
        writer.WriteStartObject();
        writer.WriteString("table", TestSequenceRunner.TableName(value.Table));
        writer.WriteNumber("address", value.Address);
        if (value.Count is { } c) writer.WriteNumber("count", c);
        if (value.Type != ValueFormat.U16) writer.WriteString("type", ValueFormats.Name(value.Type));
        if (value.Order != "abcd") writer.WriteString("order", value.Order);
        if (value.Scale != 1) writer.WriteNumber("scale", value.Scale);
        if (value.Offset != 0) writer.WriteNumber("offset", value.Offset);
        writer.WriteEndObject();
    }

    internal static DataTable ParseTable(string s) => s.ToLowerInvariant() switch
    {
        "holding" or "holdingregisters" or "holding-registers" or "hr" => DataTable.HoldingRegisters,
        "input" or "inputregisters" or "input-registers" or "ir" => DataTable.InputRegisters,
        "coil" or "coils" => DataTable.Coils,
        "discrete" or "discreteinputs" or "discrete-inputs" or "di" => DataTable.DiscreteInputs,
        _ => throw new JsonException($"Unknown table '{s}'. Use holding, input, coils or discrete."),
    };

    private static ushort ParseAddress(string s) =>
        s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && ushort.TryParse(s[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var h) ? h
        : ushort.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var d) ? d
        : throw new JsonException($"Bad address '{s}'.");

    private static ValueFormat ParseType(string s) =>
        ValueFormats.Names.Contains(s.ToLowerInvariant()) ? ValueFormats.Parse(s) : throw new JsonException($"Unknown type '{s}'. Use {string.Join(", ", ValueFormats.Names)}.");

    private static string ParseOrder(string s) =>
        ValueFormats.WordOrderNames.Contains(s.ToLowerInvariant()) ? s.ToLowerInvariant() : throw new JsonException($"Unknown word order '{s}'. Use abcd, cdab, badc or dcba.");
}
