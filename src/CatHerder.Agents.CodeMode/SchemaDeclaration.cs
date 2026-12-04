// Adapted from Pi, packages/codemode/src/declarations.ts, revision 9f9eb42.
// Copyright (c) 2026 Earendil Inc. MIT; see THIRD-PARTY-NOTICES.md.
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CatHerder.Agents.CodeMode;

/// <summary>Render JSON Schema as TypeScript for model-facing documentation, not argument validation.</summary>
public static class SchemaDeclaration
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly string[] Tags = ["minimum", "exclusiveMinimum", "maximum", "exclusiveMaximum",
        "multipleOf", "minLength", "maxLength", "pattern", "format", "minItems", "maxItems"];
    private static readonly HashSet<string> Lower = ["minimum", "exclusiveMinimum", "minLength", "minItems"];
    private static readonly HashSet<string> Upper = ["maximum", "exclusiveMaximum", "maxLength", "maxItems"];
    private static readonly Regex LineBreak = new(@"[\r\n\u2028\u2029]");

    public static string Sample(CodeModeTool tool, string id)
    {
        var guidelines = tool.Guidelines?.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => "- " + x.Trim()).ToArray() ?? [];
        var description = tool.Description.Trim() + (guidelines.Length == 0 ? "" : "\n\n" + string.Join("\n", guidelines));
        return $"{description}\n\ncodemode tool declaration:\n```ts\ndeclare const tools: {{ {id}(args: {Render(tool.InputSchema)}): Promise<{Render(tool.OutputSchema)}>; }};\n```";
    }

    internal static string CompactMember(CodeModeTool tool, string id)
    {
        // Preserve descriptions and guidelines as comments. Keep schema comments on
        // their own lines so the next member is not consumed by a line comment.
        var lines = new List<string>();
        if (id != tool.Name) lines.Add("Native name: " + tool.Name);
        lines.Add(tool.Description);
        lines.AddRange(tool.Guidelines ?? []);
        var comments = string.Join("\n", lines.SelectMany(x => LineBreak.Split(x))
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => "  // " + x.Trim()));
        var signature = $"  {id}(args: {Render(tool.InputSchema)}): Promise<{Render(tool.OutputSchema)}>;";
        return comments.Length == 0 ? signature : comments + "\n" + signature;
    }

    public static string Render(JsonElement schema, int maxChars = 16_000)
    {
        if (maxChars <= 0) throw new ArgumentOutOfRangeException(nameof(maxChars));
        var tagged = new Renderer(schema, true).Type(schema);
        if (tagged.Length <= maxChars) return tagged;
        var untagged = new Renderer(schema, false).Type(schema);
        return untagged.Length <= maxChars ? untagged : "unknown";
    }

    internal static JsonElement Get(JsonElement value, string key)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var result) ? result : default;
    internal static string? String(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    internal static JsonElement Resolve(string reference, JsonElement root)
    {
        if (reference == "#") return root;
        if (!reference.StartsWith("#/", StringComparison.Ordinal)) return default;
        var target = root;
        foreach (var part in reference[2..].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Regex.IsMatch(part, "%(?![0-9a-fA-F]{2})")) return default;
            var key = Uri.UnescapeDataString(part).Replace("~1", "/").Replace("~0", "~");
            target = Get(target, key);
        }
        return target.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Object ? target : default;
    }

    private static string Literal(JsonElement value) => JsonSerializer.Serialize(value, Json);
    private static string Union(IEnumerable<string> types)
    {
        var values = types.Distinct(StringComparer.Ordinal).ToArray();
        return values.Contains("unknown") ? "unknown" : values.Length == 0 ? "never" : string.Join(" | ", values);
    }

    private sealed class Renderer(JsonElement root, bool tags)
    {
        private readonly HashSet<string> _refs = new(StringComparer.Ordinal);
        private int _expansions;
        private int _nodes = 2048;

        public string Type(JsonElement schema, int depth = 0, string? forcedType = null)
        {
            if (depth > 32 || --_nodes < 0) return "unknown";
            if (schema.ValueKind == JsonValueKind.False) return "never";
            if (schema.ValueKind != JsonValueKind.Object) return "unknown";
            if (String(Get(schema, "$ref")) is { } reference)
            {
                if (_expansions >= 32 || !_refs.Add(reference)) return "unknown";
                try { _expansions++; return Type(Resolve(reference, root), depth + 1); }
                finally { _refs.Remove(reference); }
            }
            if (schema.TryGetProperty("const", out var constant)) return Literal(constant);
            if (Get(schema, "enum") is { ValueKind: JsonValueKind.Array } values)
                return Union(values.EnumerateArray().Take(2048).Select(Literal));
            var variants = Get(schema, "anyOf");
            if (variants.ValueKind != JsonValueKind.Array) variants = Get(schema, "oneOf");
            if (variants.ValueKind == JsonValueKind.Array)
                return Union(variants.EnumerateArray().Take(2048).Select(x => Type(x, depth + 1)));
            if (Get(schema, "allOf") is { ValueKind: JsonValueKind.Array } all)
            {
                var parts = all.EnumerateArray().Take(2048).Select(x => Type(x, depth + 1)).Where(x => x != "unknown")
                    .Select(x => x.Contains(" | ", StringComparison.Ordinal) ? "(" + x + ")" : x).ToArray();
                return parts.Length == 0 ? "unknown" : string.Join(" & ", parts);
            }
            var type = Get(schema, "type");
            if (forcedType is null && type.ValueKind == JsonValueKind.Array)
                return Union(type.EnumerateArray().Select(x => String(x) is { } t ? Type(schema, depth + 1, t) : "unknown"));
            return (forcedType ?? String(type)) switch
            {
                "string" => "string", "number" or "integer" => "number", "boolean" => "boolean", "null" => "null",
                "array" => ArrayType(schema, depth),
                "object" => ObjectType(schema, depth),
                null when schema.TryGetProperty("properties", out _) || schema.TryGetProperty("additionalProperties", out _) ||
                    schema.TryGetProperty("required", out _) => ObjectType(schema, depth),
                null when schema.TryGetProperty("items", out _) || schema.TryGetProperty("prefixItems", out _) => ArrayType(schema, depth),
                _ => "unknown"
            };
        }

        private string ArrayType(JsonElement schema, int depth)
        {
            var items = Get(schema, "items");
            if (items.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Array))
                return $"Array<{Type(items, depth + 1)}>";
            var tuple = Get(schema, "prefixItems");
            if (tuple.ValueKind != JsonValueKind.Array) tuple = items;
            return tuple.ValueKind == JsonValueKind.Array && tuple.GetArrayLength() > 0
                ? "[" + string.Join(", ", tuple.EnumerateArray().Take(2048).Select(x => Type(x, depth + 1))) + "]" : "unknown[]";
        }

        private string ObjectType(JsonElement schema, int depth)
        {
            var properties = Get(schema, "properties");
            var required = Get(schema, "required");
            var requiredNames = required.ValueKind == JsonValueKind.Array
                ? required.EnumerateArray().Select(String).OfType<string>().ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            var members = new List<string>();
            var comments = new List<string[]>();
            if (properties.ValueKind == JsonValueKind.Object)
                foreach (var p in properties.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal).Take(2048))
                {
                    if (_nodes <= 0) return "unknown";
                    var key = Regex.IsMatch(p.Name, @"^[A-Za-z_$][A-Za-z0-9_$]*$") ? p.Name : JsonSerializer.Serialize(p.Name, Json);
                    members.Add(key + (requiredNames.Contains(p.Name) ? "" : "?") + ": " + Type(p.Value, depth + 1) + ";");
                    var lines = LineBreak.Split(String(Get(p.Value, "description")) ?? "").Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                    var constraints = tags ? ConstraintTags(p.Value) : "";
                    if (constraints.Length > 0) lines.Add(constraints);
                    comments.Add(lines.ToArray());
                }
            var additional = Get(schema, "additionalProperties");
            if (additional.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False))
                members.Add("[key: string]: " + Type(additional, depth + 1) + ";");
            else if (additional.ValueKind == JsonValueKind.Undefined && members.Count == 0)
                members.Add("[key: string]: unknown;");
            if (members.Count == 0) return "{}";
            if (!comments.Any(x => x.Length > 0)) return "{ " + string.Join(" ", members) + " }";
            var linesOut = new List<string> { "{" };
            for (var i = 0; i < members.Count; i++)
            {
                if (i < comments.Count)
                    foreach (var line in comments[i]) linesOut.Add("  // " + line);
                linesOut.Add("  " + members[i].Replace("\n", "\n  "));
            }
            linesOut.Add("}");
            return string.Join("\n", linesOut);
        }
    }

    private static string ConstraintTags(JsonElement property)
    {
        if (property.ValueKind != JsonValueKind.Object) return "";
        var branches = new List<JsonElement> { property };
        var variants = Get(property, "anyOf");
        if (variants.ValueKind != JsonValueKind.Array) variants = Get(property, "oneOf");
        if (variants.ValueKind == JsonValueKind.Array)
        {
            var nonNull = variants.EnumerateArray().Where(x => String(Get(x, "type")) != "null").ToArray();
            if (nonNull.Length == 1 && nonNull[0].ValueKind == JsonValueKind.Object) branches.Add(nonNull[0]);
        }
        var result = new List<string>();
        if (branches.Any(x => IsInteger(Get(x, "type")))) result.Add("@integer");
        foreach (var keyword in Tags)
        {
            var values = branches.Select(x => Constraint(x, keyword)).ToArray();
            if (Lower.Contains(keyword) || Upper.Contains(keyword))
            {
                var numbers = values.Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetDouble()).ToArray();
                if (numbers.Length > 0) result.Add($"@{keyword} " + (Lower.Contains(keyword) ? numbers.Max() : numbers.Min()).ToString("G", System.Globalization.CultureInfo.InvariantCulture));
            }
            else
                foreach (var value in values.Where(x => x.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    .Select(x => String(x) ?? x.GetRawText()).Distinct(StringComparer.Ordinal))
                    result.Add($"@{keyword} {value}");
        }
        if (branches.Any(x => Get(x, "uniqueItems").ValueKind == JsonValueKind.True)) result.Add("@uniqueItems");
        var defaultValue = Get(property, "default");
        if (defaultValue.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) result.Add("@default " + Literal(defaultValue));
        if (Get(property, "deprecated").ValueKind == JsonValueKind.True) result.Add("@deprecated");
        return string.Join(" ", result.Where(x => x.Length <= 80)
            .Select(x => LineBreak.Replace(x, m => "\\u" + ((int)m.Value[0]).ToString("x4"))));
    }

    private static bool IsInteger(JsonElement type) => String(type) == "integer" ||
        (type.ValueKind == JsonValueKind.Array && type.EnumerateArray().Any(x => String(x) == "integer"));

    private static JsonElement Constraint(JsonElement schema, string keyword)
    {
        if (keyword is "minimum" or "maximum")
        {
            if (Get(schema, keyword == "minimum" ? "exclusiveMinimum" : "exclusiveMaximum").ValueKind == JsonValueKind.True)
                return default;
        }
        if (keyword is "exclusiveMinimum" or "exclusiveMaximum" && Get(schema, keyword).ValueKind == JsonValueKind.True)
            return Get(schema, keyword == "exclusiveMinimum" ? "minimum" : "maximum");
        return Get(schema, keyword);
    }
}
