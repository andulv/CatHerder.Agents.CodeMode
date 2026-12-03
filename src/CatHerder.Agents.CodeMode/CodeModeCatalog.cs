using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CatHerder.Agents.CodeMode.Djs;

namespace CatHerder.Agents.CodeMode;

internal sealed class CodeModeCatalog
{
    internal sealed record Entry(CodeModeTool Tool, string Id, string Description, string[] Terms);
    private readonly Dictionary<string, Entry> _names = new(StringComparer.Ordinal);
    public IReadOnlyList<Entry> Entries { get; }

    public CodeModeCatalog(IEnumerable<CodeModeTool> tools)
    {
        var entries = new List<Entry>();
        foreach (var tool in tools)
        {
            if (string.IsNullOrWhiteSpace(tool.Name) || tool.Name == "codemode")
                throw new ArgumentException("Invalid or recursive CodeMode tool name.");
            var id = Identifier(tool.Name);
            var entry = new Entry(tool, id, SchemaDeclaration.Sample(tool, id),
                Terms(tool.Name + " " + tool.Description + " " + tool.Namespace));
            if (!_names.TryAdd(tool.Name, entry) || (id != tool.Name && !_names.TryAdd(id, entry)))
                throw new ArgumentException($"Ambiguous tool name or alias: {tool.Name}");
            entries.Add(entry);
        }
        Entries = entries.AsReadOnly();
    }

    public Entry? Find(string name) => _names.GetValueOrDefault(name);

    public static string Identifier(string name)
    {
        var builder = new StringBuilder();
        foreach (var rune in name.EnumerateRunes())
        {
            var c = rune.Value;
            var valid = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_' or '$' ||
                (builder.Length > 0 && c is >= '0' and <= '9');
            builder.Append(valid ? (char)c : '_');
        }
        return builder.Length == 0 ? "_" : builder.ToString();
    }

    public object[] Search(string query, int limit, string? ns)
    {
        var candidates = Entries.Where(e => ns is null || NamespaceMatches(e.Tool.Namespace, ns)).ToArray();
        var terms = Terms(query).Distinct(StringComparer.Ordinal).ToArray();
        if (terms.Length == 0 || candidates.Length == 0) return [];
        var avg = Math.Max(1, candidates.Average(e => e.Terms.Length));
        var idf = terms.ToDictionary(term => term, term =>
        {
            var n = candidates.Count(e => e.Terms.Contains(term, StringComparer.Ordinal));
            return Math.Log(1 + (candidates.Length - n + 0.5) / (n + 0.5));
        });
        return candidates.Select(e =>
            {
                var score = terms.Sum(term =>
                {
                    var tf = e.Terms.Count(t => t == term);
                    return idf[term] * tf * 2.2 / (tf + 1.2 * (0.25 + 0.75 * e.Terms.Length / avg));
                });
                return (Entry: e, Score: score);
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).ThenBy(x => x.Entry.Id, StringComparer.Ordinal)
            .Take(limit).Select(x => (object)new { name = x.Entry.Id, description = x.Entry.Description }).ToArray();
    }

    public object? NamespaceDescription(string ns)
    {
        var matches = Entries.Where(e => NamespaceMatches(e.Tool.Namespace, ns)).ToArray();
        return matches.Length == 0 ? null : new { name = matches[0].Tool.Namespace, tools = matches.Select(e => e.Id).ToArray() };
    }

    private static bool NamespaceMatches(string? name, string query)
        => name is not null && (name == query || Identifier(name) == Identifier(query));

    private static string[] Terms(string text)
        => Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}]+").Select(m => m.Value).ToArray();
}

internal static class SchemaDeclaration
{
    public static string Sample(CodeModeTool tool, string id)
        => $"{tool.Description.Trim()}\n\ncodemode tool declaration:\n```ts\ndeclare const tools: {{ {id}(args: {Render(tool.InputSchema)}): Promise<{Render(tool.OutputSchema)}>; }};\n```";

    private static string Render(JsonElement schema)
    {
        var budget = 512;
        var rendered = Type(schema, schema, 0, ref budget);
        return rendered.Length <= 16_000 ? rendered : "unknown";
    }

    private static string Type(JsonElement schema, JsonElement root, int depth, ref int budget)
    {
        if (depth > 16 || --budget < 0) return "unknown";
        if (schema.ValueKind == JsonValueKind.False) return "never";
        if (schema.ValueKind != JsonValueKind.Object) return "unknown";
        if (schema.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String)
        {
            var path = reference.GetString()!;
            if (!path.StartsWith("#/", StringComparison.Ordinal)) return "unknown";
            var target = root;
            foreach (var part in path[2..].Split('/'))
            {
                var key = Uri.UnescapeDataString(part).Replace("~1", "/").Replace("~0", "~");
                if (target.ValueKind != JsonValueKind.Object || !target.TryGetProperty(key, out var child))
                    return "unknown";
                target = child;
            }
            return Type(target, root, depth + 1, ref budget);
        }
        if (schema.TryGetProperty("const", out var constant)) return constant.GetRawText();
        if (schema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array)
            return string.Join(" | ", values.EnumerateArray().Select(x => x.GetRawText()).Take(128));
        foreach (var key in new[] { "oneOf", "anyOf" })
        {
            if (!schema.TryGetProperty(key, out var variants) || variants.ValueKind != JsonValueKind.Array) continue;
            var parts = new List<string>();
            foreach (var variant in variants.EnumerateArray())
            {
                if (budget <= 0) return "unknown";
                parts.Add(Type(variant, root, depth + 1, ref budget));
            }
            return string.Join(" | ", parts.Distinct());
        }
        var type = schema.TryGetProperty("type", out var typeValue) && typeValue.ValueKind == JsonValueKind.String
            ? typeValue.GetString() : null;
        if (typeValue.ValueKind == JsonValueKind.Array)
            return string.Join(" | ", typeValue.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String
                ? Primitive(x.GetString()) : "unknown").Distinct());
        if (type == "object" || schema.TryGetProperty("properties", out _))
        {
            var required = schema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array
                ? req.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            var parts = new List<string>();
            if (schema.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
                foreach (var prop in props.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (budget <= 0) return "unknown";
                    var name = CodeModeCatalog.Identifier(prop.Name) == prop.Name ? prop.Name : JsonSerializer.Serialize(prop.Name);
                    parts.Add(name + (required.Contains(prop.Name) ? ": " : "?: ") +
                        Type(prop.Value, root, depth + 1, ref budget) + ";");
                }
            if (schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind != JsonValueKind.False)
                parts.Add("[key: string]: " + Type(additional, root, depth + 1, ref budget) + ";");
            if (parts.Count == 0) return "Record<string, unknown>";
            return "{ " + string.Join(" ", parts) + " }";
        }
        if (type == "array") return "Array<" + (schema.TryGetProperty("items", out var items)
            ? Type(items, root, depth + 1, ref budget) : "unknown") + ">";
        return Primitive(type);
    }

    private static string Primitive(string? type) => type switch
    {
        "integer" or "number" => "number", "string" => "string", "boolean" => "boolean",
        "null" => "null", "array" => "Array<unknown>", "object" => "Record<string, unknown>",
        _ => "unknown"
    };
}
