using System.Reflection;
using System.Text.Json.Nodes;

namespace BackDesk.Mcp;

internal static class Catalog
{
    private static readonly JsonObject Source = Load();
    internal static readonly Dictionary<string, JsonObject> Cua = Source["tools"]!.AsArray()
        .Select(t => t!.AsObject()).ToDictionary(t => t["name"]!.GetValue<string>());

    private static JsonObject Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("BackDesk.CuaTools")!;
        return JsonNode.Parse(stream)!.AsObject();
    }

    internal static JsonArray Definitions()
    {
        var result = new JsonArray(
            Tool("backdesk_status", "Read desktop status without starting Windows or Cua.", true),
            Tool("backdesk_start", "Start or reuse the background Windows desktop. Use explicitly after a manual stop. Does not open a viewer or credential dialog.", false),
            Tool("backdesk_stop", "Sign out the owned background desktop and close its applications. Only use when the whole desktop should end; never as MCP disconnect cleanup.", false, true),
            Tool("backdesk_show", "Open the desktop monitor. Showing the monitor alone does not create a Windows child session.", false));
        foreach (var tool in Cua.Values) result.Add(tool.DeepClone());
        return result;
    }

    private static JsonObject Tool(string name, string description, bool readOnly, bool destructive = false) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject(), ["additionalProperties"] = false },
        ["annotations"] = new JsonObject { ["readOnlyHint"] = readOnly, ["destructiveHint"] = destructive, ["idempotentHint"] = true }
    };

    internal static string? Validate(string name, JsonObject args)
    {
        if (name is "backdesk_status" or "backdesk_start" or "backdesk_stop" or "backdesk_show")
            return args.Count == 0 ? null : "This tool takes no arguments.";
        if (!Cua.TryGetValue(name, out var tool)) return "Unknown tool.";
        return ValidateValue(args, tool["inputSchema"]!, "arguments");
    }

    // Common schema checks run before desktop startup. The pinned Cua registry remains authoritative.
    private static string? ValidateValue(JsonNode? value, JsonNode schema, string path)
    {
        string? type = schema["type"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
        bool valid = type switch
        {
            "object" => value is JsonObject,
            "array" => value is JsonArray,
            "string" => value is JsonValue s && s.TryGetValue<string>(out _),
            "boolean" => value is JsonValue b && b.TryGetValue<bool>(out _),
            "integer" => value is JsonValue i && i.TryGetValue<long>(out _),
            "number" => value is JsonValue n && n.TryGetValue<double>(out _),
            "null" => value is null,
            _ => true
        };
        if (!valid) return $"{path} must be {type}.";
        if (schema["enum"] is JsonArray values && !values.Any(x => JsonNode.DeepEquals(x, value))) return $"{path} is not an allowed value.";
        if (value is JsonObject obj)
        {
            if (schema["required"] is JsonArray required)
                foreach (var key in required) if (!obj.ContainsKey(key!.GetValue<string>())) return $"{path}.{key} is required.";
            var properties = schema["properties"] as JsonObject;
            foreach (var (key, child) in obj)
            {
                if (properties?[key] is JsonNode childSchema)
                {
                    if (ValidateValue(child, childSchema, path + "." + key) is { } error) return error;
                }
                else if (schema["additionalProperties"] is JsonValue extra && extra.TryGetValue<bool>(out bool allowed) && !allowed)
                    return $"Unexpected argument: {key}.";
            }
        }
        if (value is JsonArray array && schema["items"] is JsonObject items)
            for (int i = 0; i < array.Count; i++) if (ValidateValue(array[i], items, $"{path}[{i}]") is { } error) return error;
        if (value is JsonValue numeric && numeric.TryGetValue<double>(out double number))
        {
            if (schema["minimum"] is JsonValue min && min.TryGetValue<double>(out double lo) && number < lo) return $"{path} is below its minimum.";
            if (schema["maximum"] is JsonValue max && max.TryGetValue<double>(out double hi) && number > hi) return $"{path} exceeds its maximum.";
        }
        return null;
    }
}
