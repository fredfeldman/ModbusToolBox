using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol.Data;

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

    public static string TestSequence() => Generate(typeof(Testing.TestSequence), "Modbus Tool Box test sequence",
        "Steps of request → expected reply, value, exception or time limit, run with 'mbtb test run sequence.json'.",
        Testing.TestSequence.JsonOptions);

    /// <summary>A JSON Schema for any of the tool's file types, with the shared conventions (formulas, targets, "$schema").</summary>
    public static string Generate(Type type, string title, string description, JsonSerializerOptions? baseOptions = null)
    {
        var options = new JsonSerializerOptions(baseOptions ?? Simulation.DeviceProfile.JsonOptions) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var exporter = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (ctx, node) =>
            {
                // Formulas are a number or a string.
                if (ctx.TypeInfo.Type == typeof(Formula) || ctx.TypeInfo.Type == typeof(Formula?))
                    return new JsonObject { ["type"] = new JsonArray("number", "string"), ["description"] = "A number or a formula, e.g. \"Speed * 2\"." };
                // Read/write targets are a point name or a table address.
                if (ctx.TypeInfo.Type == typeof(Testing.TargetSpec))
                    return new JsonObject
                    {
                        ["description"] = "A point name from the profile, or { table, address, count, type, order, scale, offset }.",
                        ["anyOf"] = new JsonArray(
                            new JsonObject { ["type"] = "string" },
                            new JsonObject
                            {
                                ["type"] = "object",
                                ["additionalProperties"] = false,
                                ["properties"] = new JsonObject
                                {
                                    ["point"] = new JsonObject { ["type"] = "string" },
                                    ["table"] = new JsonObject { ["enum"] = new JsonArray("holding", "input", "coils", "discrete") },
                                    ["address"] = new JsonObject { ["type"] = new JsonArray("integer", "string"), ["description"] = "0–65535, or \"0x…\" hex." },
                                    ["count"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
                                    ["type"] = new JsonObject { ["enum"] = new JsonArray([.. ValueFormats.Names.Select(n => (JsonNode)n)]) },
                                    ["order"] = new JsonObject { ["enum"] = new JsonArray([.. ValueFormats.WordOrderNames.Select(n => (JsonNode)n)]) },
                                    ["scale"] = new JsonObject { ["type"] = "number" },
                                    ["offset"] = new JsonObject { ["type"] = "number" },
                                },
                            }),
                    };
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
        if (result["properties"] is JsonObject props && !props.ContainsKey("$schema")) props["$schema"] = new JsonObject { ["type"] = "string" };
        return result.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
