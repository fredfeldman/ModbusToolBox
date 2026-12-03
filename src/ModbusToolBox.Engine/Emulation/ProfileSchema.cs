using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using ModbusToolBox.Engine.Simulation;

namespace ModbusToolBox.Engine.Emulation;

/// <summary>
/// JSON Schemas for device profiles and plant files (PLAN.md §2: "JSON with a published JSON Schema"),
/// generated from the classes so they never drift. Editors such as VS Code use them for completion and
/// checking when a file has <c>"$schema": "…/device-profile.schema.json"</c>.
/// </summary>
public static class ProfileSchema
{
    public static string DeviceProfile() => Generate(typeof(DeviceProfile), "Modbus Tool Box device profile",
        $"Emulated Modbus device: identity, link behaviour, register map, points, state machine, write rules and quirks. Schema version {Simulation.DeviceProfile.CurrentSchemaVersion}.");

    public static string Plant() => Generate(typeof(PlantFile), "Modbus Tool Box plant file",
        "Emulated devices on TCP, UDP and serial endpoints, run with 'mbtb emulate plant.json'.");

    private static string Generate(Type type, string title, string description)
    {
        var options = new JsonSerializerOptions(Simulation.DeviceProfile.JsonOptions) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var exporter = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (ctx, node) =>
            {
                // Formulas are a number or a string.
                if (ctx.TypeInfo.Type == typeof(Formula) || ctx.TypeInfo.Type == typeof(Formula?))
                    return new JsonObject { ["type"] = new JsonArray("number", "string"), ["description"] = "A number or a formula, e.g. \"Speed * 2\"." };
                return node;
            },
        };
        var schema = options.GetJsonSchemaAsNode(type, exporter).AsObject();
        var result = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = title,
            ["description"] = description,
        };
        foreach (var (key, value) in schema.ToList())
        {
            schema.Remove(key);
            result[key] = value;
        }
        // Let files carry their own "$schema" reference.
        if (result["properties"] is JsonObject props) props["$schema"] = new JsonObject { ["type"] = "string" };
        return result.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
