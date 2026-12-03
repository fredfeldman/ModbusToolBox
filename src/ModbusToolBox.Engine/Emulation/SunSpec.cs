using System.Globalization;
using System.Reflection;
using System.Text.Json;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Engine.Emulation;

/// <summary>A point of a SunSpec model definition [SUNSPEC].</summary>
public sealed record SunSpecPoint(string Name, string Type, int Size, string? ScaleFactor, string? Units, bool Writable,
    bool Mandatory, string? Value, string? Label, IReadOnlyDictionary<string, long>? Symbols);

/// <summary>A group of points, possibly repeated (e.g. one per string or module).</summary>
public sealed record SunSpecGroup(string Name, IReadOnlyList<SunSpecPoint> Points, IReadOnlyList<SunSpecGroup> Groups, string? Count);

/// <summary>One SunSpec model definition, as published in the SunSpec models repository (JSON).</summary>
public sealed record SunSpecModel(int Id, string Name, string? Label, SunSpecGroup Group)
{
    /// <summary>Registers in the model after ID and L (the value of L), with repeating groups repeated <paramref name="repeats"/> times.</summary>
    public int Length(Func<string, int>? repeats = null) => Size(Group, repeats ?? (_ => 1), top: true);

    private static int Size(SunSpecGroup g, Func<string, int> repeats, bool top)
    {
        var points = g.Points.Where(p => !(top && p.Name is "ID" or "L")).Sum(p => p.Size);
        return points + g.Groups.Sum(c => Size(c, repeats, false) * Count(c, repeats));
    }

    internal static int Count(SunSpecGroup g, Func<string, int> repeats) =>
        g.Count is null ? 1 : int.TryParse(g.Count, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : repeats(g.Count);
}

/// <summary>One model in the chain to build, with start values by point name (without the "M103." prefix).</summary>
public sealed record SunSpecModelInstance(SunSpecModel Model)
{
    public Dictionary<string, string> Values { get; init; } = [];
    public Dictionary<string, PointSource> Sources { get; init; } = [];

    /// <summary>How many times a repeating group appears, by the name of its count point or the group name.</summary>
    public Dictionary<string, int> Repeats { get; init; } = [];
}

/// <summary>
/// Builds device profiles for SunSpec devices (solar inverters, meters, batteries) from the SunSpec model
/// definitions [SUNSPEC]: the "SunS" marker at the base address, then each model as ID, L and its points,
/// then the end model (0xFFFF, 0). Points are named "M{id}.{name}"; scale-factor points ("…_SF") set the
/// scale of the points that use them, so engineering values work in formulas and the editor.
/// </summary>
public static class SunSpec
{
    /// <summary>"SunS" as two registers: 0x5375 0x6E53 [SUNSPEC].</summary>
    public static readonly ushort[] Marker = [0x5375, 0x6E53];

    /// <summary>The usual base addresses; 40000 (register 40001) is the most common [SUNSPEC].</summary>
    public static readonly ushort[] BaseAddresses = [40000, 0, 50000];

    private const string ResourcePrefix = "sunspec/";

    /// <summary>Model definitions shipped with the tool (a subset; point at the SunSpec models repository for the rest).</summary>
    public static IReadOnlyList<int> BuiltInModels =>
        [.. typeof(SunSpec).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .Select(n => int.Parse(Path.GetFileNameWithoutExtension(n).Replace("model_", ""), CultureInfo.InvariantCulture))
            .Order()];

    public static SunSpecModel BuiltIn(int id)
    {
        var name = $"{ResourcePrefix}model_{id}.json";
        using var stream = typeof(SunSpec).Assembly.GetManifestResourceStream(name)
            ?? throw new FileNotFoundException($"SunSpec model {id} isn't built in (have {string.Join(", ", BuiltInModels)}); give the model's JSON file from the SunSpec models repository.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>A model by number (built in) or a path to a model JSON file.</summary>
    public static SunSpecModel Load(string idOrPath) =>
        int.TryParse(idOrPath, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? BuiltIn(id) : Parse(File.ReadAllText(idOrPath));

    /// <summary>Parses a model definition in the SunSpec models repository's JSON format.</summary>
    public static SunSpecModel Parse(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        if (!root.TryGetProperty("id", out var idEl) || !root.TryGetProperty("group", out var groupEl))
            throw new FormatException("Not a SunSpec model definition: it needs 'id' and 'group'.");
        var group = ParseGroup(groupEl);
        if (group.Points.Count < 2 || group.Points[0].Name != "ID" || group.Points[1].Name != "L")
            throw new FormatException($"SunSpec model {idEl}: the top group must start with the ID and L points.");
        return new SunSpecModel(idEl.GetInt32(), group.Name, Str(groupEl, "label"), group);
    }

    private static SunSpecGroup ParseGroup(JsonElement g)
    {
        var points = new List<SunSpecPoint>();
        if (g.TryGetProperty("points", out var ps))
        {
            foreach (var p in ps.EnumerateArray())
            {
                var type = Str(p, "type") ?? "uint16";
                Dictionary<string, long>? symbols = null;
                if (p.TryGetProperty("symbols", out var sy))
                    symbols = sy.EnumerateArray().ToDictionary(s => Str(s, "name") ?? "?", s => s.GetProperty("value").GetInt64());
                points.Add(new SunSpecPoint(
                    Str(p, "name") ?? throw new FormatException("A SunSpec point has no name."),
                    type,
                    p.TryGetProperty("size", out var size) ? size.GetInt32() : DefaultSize(type),
                    p.TryGetProperty("sf", out var sf) ? sf.ValueKind == JsonValueKind.Number ? sf.GetRawText() : sf.GetString() : null,
                    Str(p, "units"),
                    Str(p, "access") == "RW",
                    Str(p, "mandatory") == "M",
                    p.TryGetProperty("value", out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText() : null,
                    Str(p, "label"),
                    symbols));
            }
        }
        var groups = g.TryGetProperty("groups", out var gs) ? gs.EnumerateArray().Select(ParseGroup).ToList() : [];
        string? count = g.TryGetProperty("count", out var c) ? c.ValueKind == JsonValueKind.Number ? c.GetRawText() : c.GetString() : null;
        return new SunSpecGroup(Str(g, "name") ?? "group", points, groups, count);
    }

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int DefaultSize(string type) => type switch
    {
        "int32" or "uint32" or "acc32" or "float32" or "bitfield32" or "enum32" or "ipaddr" => 2,
        "int64" or "uint64" or "acc64" or "float64" or "bitfield64" => 4,
        "eui48" => 4,
        "ipv6addr" => 8,
        _ => 1,
    };

    /// <summary>
    /// Builds a profile with the models in order, starting at <paramref name="baseAddress"/> in the holding registers.
    /// </summary>
    public static DeviceProfile BuildProfile(string name, IReadOnlyList<SunSpecModelInstance> models, ushort baseAddress = 40000, string? description = null)
    {
        if (models.Count == 0) throw new ArgumentException("Give at least one model (model 1, Common, comes first).", nameof(models));
        var points = new List<PointDefinition>
        {
            new() { Name = "SunS", Address = baseAddress, Type = ValueFormat.Ascii, Size = 2, Text = "SunS", Access = PointAccess.ReadOnly, NonVolatile = true,
                    Description = "SunSpec marker 0x5375 0x6E53 [SUNSPEC]." },
        };
        var address = baseAddress + 2;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var inst in models)
        {
            var model = inst.Model;
            var prefix = $"M{model.Id}.";
            int Repeat(string countName) =>
                inst.Repeats.TryGetValue(countName, out var n) ? n
                : inst.Values.TryGetValue(countName, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var nv) ? nv
                : 1;
            var length = model.Length(Repeat);
            var modelPoints = new List<PointDefinition>();
            AddGroup(model.Group, prefix, top: true);
            var known = modelPoints.Select(p => p.Name[prefix.Length..]).ToHashSet(StringComparer.Ordinal);
            if (inst.Values.Keys.Concat(inst.Sources.Keys).FirstOrDefault(k => !known.Contains(k)) is { } unknown)
                throw new ArgumentException($"Model {model.Id} has no point '{unknown}'.");

            // Scale factors: a point with "sf": "W_SF" gets scale 10^(W_SF's value) when that value is known.
            var byName = modelPoints.ToDictionary(p => p.Name);
            for (var i = 0; i < modelPoints.Count; i++)
            {
                var p = modelPoints[i];
                if (SfOf(p) is not { } sf) continue;
                var sfValue = int.TryParse(sf, NumberStyles.Integer, CultureInfo.InvariantCulture, out var constant) ? constant
                    : byName.TryGetValue(ScopeName(p.Name, sf), out var sfPoint) && sfPoint.Value is { } sv ? (int)sv
                    : (int?)null;
                // Given values are engineering units; "not implemented" markers are raw register values and stay raw.
                if (sfValue is { } e and >= -10 and <= 10 && e != 0) // -32768 means the scale factor isn't implemented
                    modelPoints[i] = p with { Scale = Math.Pow(10, e), Value = p.Value is { } raw && IsNotImplemented(p, raw) ? raw * Math.Pow(10, e) : p.Value };
            }
            points.AddRange(modelPoints.Select(p => p with { Description = StripSf(p.Description) }));
            if (address > 0x10000) throw new ArgumentException($"The model chain runs past address 65535 (base {baseAddress}).");

            void AddGroup(SunSpecGroup g, string scope, bool top)
            {
                foreach (var sp in g.Points)
                {
                    var full = scope + sp.Name;
                    var p = ToPoint(sp, full, (ushort)address, inst, model, length, top);
                    modelPoints.Add(p);
                    address += sp.Size;
                }
                foreach (var child in g.Groups)
                {
                    var n = SunSpecModel.Count(child, Repeat);
                    for (var i = 1; i <= n; i++)
                        AddGroup(child, n == 1 && child.Count is null ? $"{scope}{child.Name}." : $"{scope}{child.Name}{i}.", top: false);
                }
            }
        }
        points.Add(new PointDefinition { Name = "End.ID", Address = (ushort)address, Value = 0xFFFF, Access = PointAccess.ReadOnly, NonVolatile = true, Description = "End model [SUNSPEC]." });
        points.Add(new PointDefinition { Name = "End.L", Address = (ushort)(address + 1), Value = 0, Access = PointAccess.ReadOnly, NonVolatile = true });

        string? Common(string point) => models.FirstOrDefault(m => m.Model.Id == 1)?.Values.GetValueOrDefault(point);
        return new DeviceProfile
        {
            Name = name,
            Description = description ?? $"SunSpec device: models {string.Join(", ", models.Select(m => m.Model.Id))} at base address {baseAddress}.",
            Source = "SunSpec model definitions [SUNSPEC]",
            Identity = new DeviceIdentity
            {
                VendorName = Common("Mn") ?? "SunSpec device",
                ProductCode = Common("Md") ?? "",
                MajorMinorRevision = Common("Vr") ?? "",
                ProductName = Common("Md"),
                ModelName = Common("Md"),
                UserApplicationName = null,
                VendorUrl = null,
                AdditionalData = Common("SN"),
            },
            Link = new LinkBehaviour { SupportedFunctions = [0x03, 0x06, 0x10, 0x11, 0x2B], MaxQuantity = new() { [0x03] = 125 } },
            Blocks = [],
            Points = points,
            Files = [],
            Fifos = [],
        };
    }

    private static string? StripSf(string? description) =>
        description is not null && description.StartsWith("sf:", StringComparison.Ordinal) ? description[(description.IndexOf('|') + 1)..].Trim() : description;

    private static string? SfOf(PointDefinition p) =>
        p.Description is { } d && d.StartsWith("sf:", StringComparison.Ordinal) ? d[3..d.IndexOf('|')] : null;

    /// <summary>"M160.module2.DCA" + "DCA_SF" → "M160.DCA_SF" (scale factors live at the model's top level).</summary>
    private static string ScopeName(string pointName, string sf) => pointName[..(pointName.IndexOf('.') + 1)] + sf;

    private static bool IsNotImplemented(PointDefinition p, double raw) => p.Type switch
    {
        ValueFormat.S16 => raw == -32768,
        ValueFormat.U16 => raw == 0xFFFF,
        ValueFormat.S32 => raw == int.MinValue,
        ValueFormat.U32 => raw == uint.MaxValue,
        _ => false,
    };

    private static PointDefinition ToPoint(SunSpecPoint sp, string name, ushort address, SunSpecModelInstance inst, SunSpecModel model, int length, bool top)
    {
        var shortName = name[(name.IndexOf('.') + 1)..];
        var type = sp.Type switch
        {
            "int16" or "sunssf" => ValueFormat.S16,
            "int32" => ValueFormat.S32,
            "int64" => ValueFormat.S64,
            "uint32" or "acc32" or "enum32" or "bitfield32" or "ipaddr" => ValueFormat.U32,
            "uint64" or "acc64" or "bitfield64" => ValueFormat.U64,
            "float32" => ValueFormat.F32,
            "float64" => ValueFormat.F64,
            "string" or "eui48" or "ipv6addr" => ValueFormat.Ascii,
            _ => ValueFormat.U16, // uint16, acc16, enum16, bitfield16, count, pad
        };

        string? text = null;
        double? value = null;
        if (top && sp.Name == "ID") value = model.Id;
        else if (top && sp.Name == "L") value = length;
        else if (inst.Values.TryGetValue(shortName, out var given))
        {
            if (type == ValueFormat.Ascii) text = given;
            else value = double.Parse(given, NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        else if (sp.Value is { } fixedValue && type != ValueFormat.Ascii && double.TryParse(fixedValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var fv))
            value = fv;
        else if (type == ValueFormat.Ascii) text = sp.Value ?? "";
        else if (!sp.Mandatory || sp.Type == "pad")
            value = NotImplemented(sp.Type); // [SUNSPEC] "not implemented" values for optional points
        else value = 0;

        Dictionary<string, string>? labels = null;
        Dictionary<string, int>? bits = null;
        if (sp.Symbols is { } symbols)
        {
            if (sp.Type.StartsWith("bitfield", StringComparison.Ordinal)) bits = symbols.ToDictionary(s => s.Key, s => (int)s.Value);
            else labels = symbols.ToDictionary(s => s.Value.ToString(CultureInfo.InvariantCulture), s => s.Key);
        }

        return new PointDefinition
        {
            Name = name,
            Description = (sp.ScaleFactor is { } sf ? $"sf:{sf}|" : "") + (sp.Label ?? sp.Name),
            Unit = sp.Units,
            Table = DataTable.HoldingRegisters,
            Address = address,
            Type = type,
            Size = type == ValueFormat.Ascii ? sp.Size : null,
            Access = sp.Writable ? PointAccess.ReadWrite : PointAccess.ReadOnly,
            Value = value,
            Text = text,
            Source = inst.Sources.GetValueOrDefault(shortName),
            NonVolatile = sp.Writable || sp.Type == "sunssf" || top && sp.Name is "ID" or "L",
            Enum = labels,
            Bits = bits,
        };
    }

    /// <summary>The value SunSpec uses for "not implemented" [SUNSPEC].</summary>
    public static double NotImplemented(string type) => type switch
    {
        "int16" or "sunssf" => -32768,
        "int32" => int.MinValue,
        "int64" => long.MinValue,
        "uint32" or "enum32" or "bitfield32" or "ipaddr" => uint.MaxValue,
        "uint64" or "bitfield64" => ulong.MaxValue,
        "acc16" or "acc32" or "acc64" => 0,
        "pad" => 0x8000,
        "float32" or "float64" => double.NaN,
        _ => 0xFFFF,
    };
}
