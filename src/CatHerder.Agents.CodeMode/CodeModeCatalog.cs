// Search algorithm adapted from Pi, packages/coding-agent/src/extensions/tool-search/tool.ts, revision 9f9eb42.
// Copyright (c) 2026 Earendil Inc. MIT; see THIRD-PARTY-NOTICES.md.
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CatHerder.Agents.CodeMode;

internal sealed class CodeModeCatalog
{
    internal sealed record Entry(CodeModeTool Tool, string Id, string Description,
        HashSet<string> NameTerms, HashSet<string> LocalTerms, Dictionary<string, int> TextCounts,
        int TextLength, HashSet<string> NamespaceTerms);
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
            var parts = new List<string> { tool.Description };
            SchemaText(tool.InputSchema, tool.InputSchema, parts, new HashSet<string>(), 0);
            var counts = Terms(string.Join(" ", parts)).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
            var entry = new Entry(tool, id, SchemaDeclaration.Sample(tool, id),
                Terms(tool.Name).ToHashSet(), Terms(tool.Name.Split("__")[^1]).ToHashSet(), counts,
                counts.Values.Sum(), Terms(string.Join(" ", tool.Namespace, tool.NamespaceDescription, tool.NamespaceInstructions)).ToHashSet());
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

    /// <summary>
    /// What searchTools() and ALL_TOOLS carry: the tool's own description on one line (at most 256
    /// characters); describeTool(name) returns the full declaration.
    /// </summary>
    internal static string DiscoveryDescription(Entry entry)
    {
        var description = Regex.Replace(entry.Tool.Description.Trim(), @"\s+", " ");
        const int maxChars = 256;
        return description.Length <= maxChars ? description : description[..maxChars] + "…";
    }

    public object[] Search(string query, int limit, string? ns)
    {
        var candidates = Entries.Where(e => string.IsNullOrEmpty(ns) || NamespaceMatches(e.Tool, ns)).ToArray();
        var terms = Terms(query).ToHashSet();
        if (terms.Count == 0 || candidates.Length == 0 || limit <= 0) return [];
        var avg = candidates.Average(e => e.TextLength);
        if (avg == 0) avg = 1;
        var idf = terms.ToDictionary(term => term, term =>
        {
            var n = candidates.Count(e => e.NameTerms.Contains(term) || e.TextCounts.ContainsKey(term) || e.NamespaceTerms.Contains(term));
            return Math.Log(1 + (candidates.Length - n + 0.5) / (n + 0.5));
        });
        var bonus = idf.Values.Sum();
        var normalized = NormalizeName(query);
        return candidates.Select(e =>
            {
                var norm = 1.2 * (0.25 + 0.75 * e.TextLength / avg);
                var score = 0.0;
                var covered = 0;
                foreach (var term in terms)
                {
                    var count = e.TextCounts.GetValueOrDefault(term);
                    var weight = (e.NameTerms.Contains(term) ? 3 : 0) + (e.NamespaceTerms.Contains(term) ? 0.5 : 0)
                        + count * 2.2 / (count + norm);
                    if (weight > 0) covered++;
                    score += weight * idf[term];
                }
                if (score > 0 && e.LocalTerms.Count > 0 && e.LocalTerms.IsSubsetOf(terms)) score += bonus;
                var name = NormalizeName(e.Tool.Name);
                return (Entry: e, Score: score, Covered: covered, Exact: name == normalized || name.EndsWith("__" + normalized, StringComparison.Ordinal));
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Exact).ThenByDescending(x => x.Covered).ThenByDescending(x => x.Score)
            .Take(limit).Select(x => (object)new { name = x.Entry.Id, description = DiscoveryDescription(x.Entry) }).ToArray();
    }

    public object? NamespaceDescription(string ns)
    {
        var matches = Entries.Where(e => NamespaceMatches(e.Tool, ns)).ToArray();
        if (matches.Length == 0) return null;
        var tool = matches[0].Tool;
        var value = new Dictionary<string, object?> { ["name"] = tool.Namespace };
        if (!string.IsNullOrEmpty(tool.NamespaceDescription)) value["description"] = tool.NamespaceDescription;
        if (!string.IsNullOrEmpty(tool.NamespaceInstructions)) value["instructions"] = tool.NamespaceInstructions;
        value["tools"] = matches.Select(e => e.Id).ToArray();
        return value;
    }

    private static bool NamespaceMatches(CodeModeTool tool, string query)
        => tool.Namespace is not null && new[] { tool.Namespace }.Concat(tool.NamespaceAliases ?? [])
            .Any(name => name == query || Identifier(name) == Identifier(query));

    private static string NormalizeName(string name) => Regex.Replace(name.Trim().ToLowerInvariant(), @"[^a-z0-9_$]", "_");
    private static readonly HashSet<string> StopWords = ["a","an","and","are","as","at","be","by","for","from","in","is","it","of","on","or","that","the","this","to","with"];

    private static string[] Terms(string text)
    {
        var split = Regex.Replace(text.Normalize(), "([a-z0-9])([A-Z])", "$1 $2");
        split = Regex.Replace(split, "([A-Z]+)([A-Z][a-z])", "$1 $2").ToLowerInvariant();
        return Regex.Matches(split, @"[\p{L}\p{M}\p{N}]+").Select(m => m.Value)
            .Where(x => !StopWords.Contains(x)).Select(Stem).ToArray();
    }

    private static string Stem(string word)
    {
        if (!Regex.IsMatch(word, "^[a-z0-9]+$")) return word;
        if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal)) return word[..^3] + "y";
        if (word.Length > 4 && Regex.IsMatch(word, "(ches|shes|sses|xes|zes)$")) return word[..^2];
        if (word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal)) return word[..^1];
        return word;
    }

    private static void SchemaText(JsonElement schema, JsonElement root, List<string> parts, HashSet<string> seen, int depth)
    {
        if (depth > 32 || parts.Count >= 2048 || schema.ValueKind != JsonValueKind.Object) return;
        if (SchemaDeclaration.String(SchemaDeclaration.Get(schema, "$ref")) is { } reference && seen.Count < 32 && seen.Add(reference))
            SchemaText(SchemaDeclaration.Resolve(reference, root), root, parts, seen, depth + 1);
        if (SchemaDeclaration.String(SchemaDeclaration.Get(schema, "description")) is { } description) parts.Add(description);
        var props = SchemaDeclaration.Get(schema, "properties");
        if (props.ValueKind == JsonValueKind.Object)
            foreach (var property in props.EnumerateObject())
            {
                if (parts.Count >= 2048) break;
                parts.Add(property.Name);
                SchemaText(property.Value, root, parts, seen, depth + 1);
            }
        SchemaText(SchemaDeclaration.Get(schema, "items"), root, parts, seen, depth + 1);
        foreach (var key in new[] { "anyOf", "oneOf", "allOf" })
            if (SchemaDeclaration.Get(schema, key) is { ValueKind: JsonValueKind.Array } variants)
                foreach (var variant in variants.EnumerateArray().Take(2048))
                    SchemaText(variant, root, parts, seen, depth + 1);
    }
}
