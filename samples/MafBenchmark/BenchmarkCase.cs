using System.Collections.Concurrent;
using System.Text.Json;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using Microsoft.Extensions.AI;

namespace MafBenchmark;

public sealed record BenchmarkTurn(string Prompt, string ExpectedJson, string ReferenceScript);
public sealed record BenchmarkCase(string Name, string Description, IReadOnlyList<CodeModeFunctionTool> Tools,
    IReadOnlyList<BenchmarkTurn> Turns, IReadOnlyList<string> RequiredCalls, CallLedger Ledger);

public sealed class CallLedger
{
    private readonly ConcurrentQueue<string> _calls = new();
    private int _active, _peak;
    public string[] Calls => _calls.ToArray();
    public int PeakConcurrency => Volatile.Read(ref _peak);

    public void Mark(string name) => _calls.Enqueue(name);
    public async Task<T> RunAsync<T>(string name, Func<T> action, CancellationToken ct)
    {
        Mark(name);
        var active = Interlocked.Increment(ref _active);
        int peak;
        do
        {
            peak = Volatile.Read(ref _peak);
            if (peak >= active) break;
        } while (Interlocked.CompareExchange(ref _peak, active, peak) != peak);
        try
        {
            await Task.Delay(50, ct);
            return action();
        }
        finally { Interlocked.Decrement(ref _active); }
    }
}

public sealed record TurnScore(
    bool Correct, string? Reason,
    bool FormatCompliant, bool SemanticCorrect, string? SemanticReason);
public sealed record TurnOperationalScore(bool Correct, string[] MissingCalls, int DecoyCalls,
    int ProhibitedRepeatCalls, string[] Calls);
public sealed record CaseScore(
    bool Correct, int CorrectTurns, int TotalTurns,
    bool StrictAnswerCorrect, int StrictCorrectTurns,
    bool SemanticCorrect, int SemanticCorrectTurns,
    bool OperationalCorrect,
    string[] MissingCalls, int DecoyCalls, int ProhibitedRepeatCalls);

public static class BenchmarkScoring
{
    public static TurnScore ScoreTurn(string answer, string expectedJson)
    {
        var strict = TryParseWholeJson(answer, out var strictJson);
        using var expected = JsonDocument.Parse(expectedJson);
        var strictCorrect = strict && Equal(strictJson, expected.RootElement);
        var strictReason = strictCorrect ? null : !strict
            ? "Answer is not a single valid JSON value."
            : "JSON differs from the expected result.";

        var candidates = ExtractJsonValues(answer).ToArray();
        var semantic = candidates.Length == 1 && Equal(candidates[0].Element, expected.RootElement);
        var semanticReason = semantic ? null : candidates.Length == 0
            ? "No JSON value was found."
            : candidates.Length > 1
                ? "Multiple JSON values make the answer ambiguous."
                : "JSON differs from the expected result.";
        foreach (var candidate in candidates) candidate.Document.Dispose();
        return new(strictCorrect, strictReason, strict, semantic, semanticReason);
    }

    private static bool TryParseWholeJson(string answer, out JsonElement value)
    {
        var s = answer.Trim();
        // A single Markdown JSON fence remains strict-format compliant, for continuity.
        if (s.StartsWith("```", StringComparison.Ordinal) && s.EndsWith("```", StringComparison.Ordinal))
        {
            var newline = s.IndexOf('\n');
            if (newline >= 0) s = s[(newline + 1)..^3].Trim();
        }
        try
        {
            using var document = JsonDocument.Parse(s);
            value = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            value = default;
            return false;
        }
    }

    private static IEnumerable<(JsonDocument Document, JsonElement Element)> ExtractJsonValues(string text)
    {
        for (var start = 0; start < text.Length; start++)
        {
            if (text[start] is not ('{' or '[')) continue;
            var depth = 0;
            var inString = false;
            var escaped = false;
            for (var end = start; end < text.Length; end++)
            {
                var ch = text[end];
                if (inString)
                {
                    if (escaped) escaped = false;
                    else if (ch == '\\') escaped = true;
                    else if (ch == '"') inString = false;
                    continue;
                }
                if (ch == '"') inString = true;
                else if (ch is '{' or '[') depth++;
                else if (ch is '}' or ']')
                {
                    depth--;
                    if (depth == 0)
                    {
                        JsonDocument? document = null;
                        try { document = JsonDocument.Parse(text[start..(end + 1)]); }
                        catch (JsonException) { }
                        if (document is not null)
                        {
                            yield return (document, document.RootElement);
                            start = end;
                        }
                        break;
                    }
                }
            }
        }
    }

    private static bool Equal(JsonElement actual, JsonElement expected)
    {
        if (actual.ValueKind != expected.ValueKind) return false;
        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
                var ap = actual.EnumerateObject().ToArray();
                var ep = expected.EnumerateObject().ToArray();
                return ap.Length == ep.Length && ap.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() == ap.Length &&
                    ep.All(p => actual.TryGetProperty(p.Name, out var value) && Equal(value, p.Value));
            case JsonValueKind.Array:
                return actual.GetArrayLength() == expected.GetArrayLength() &&
                    actual.EnumerateArray().Zip(expected.EnumerateArray()).All(p => Equal(p.First, p.Second));
            case JsonValueKind.Number:
                return actual.TryGetDecimal(out var a) && expected.TryGetDecimal(out var e) && a == e;
            case JsonValueKind.String: return actual.GetString() == expected.GetString();
            default: return actual.GetRawText() == expected.GetRawText();
        }
    }

    public static TurnOperationalScore ScoreTurnOperations(BenchmarkCase scenario, int turnIndex,
        IReadOnlyList<string> calls)
    {
        IReadOnlyList<string> required = scenario.Turns.Count == 1 || turnIndex == 0
            ? scenario.RequiredCalls : [];
        var missing = required.Except(calls, StringComparer.Ordinal).ToArray();
        var decoys = calls.Count(x => x.StartsWith("decoy:", StringComparison.Ordinal));
        var repeats = scenario.Name == "failures"
            ? calls.GroupBy(x => x).Sum(g => Math.Max(0, g.Count() - 1)) : 0;
        var prohibitedSessionCalls = scenario.Name == "session" && turnIndex > 0 ? calls.Count : 0;
        return new(missing.Length == 0 && decoys == 0 && repeats == 0 && prohibitedSessionCalls == 0,
            missing, decoys, repeats + prohibitedSessionCalls, calls.ToArray());
    }

    public static CaseScore Score(BenchmarkCase scenario, IReadOnlyList<TurnScore> turns)
    {
        var calls = scenario.Ledger.Calls;
        var missing = scenario.RequiredCalls.Except(calls, StringComparer.Ordinal).ToArray();
        var decoys = calls.Count(x => x.StartsWith("decoy:", StringComparison.Ordinal));
        var repeats = scenario.Name is "session" or "failures"
            ? calls.GroupBy(x => x).Sum(g => Math.Max(0, g.Count() - 1)) : 0;
        var strictCorrectTurns = turns.Count(x => x.Correct);
        var semanticCorrectTurns = turns.Count(x => x.SemanticCorrect);
        var strictCorrect = strictCorrectTurns == scenario.Turns.Count && turns.Count == scenario.Turns.Count;
        var semanticCorrect = semanticCorrectTurns == scenario.Turns.Count && turns.Count == scenario.Turns.Count;
        var operationalCorrect = missing.Length == 0 && decoys == 0 && repeats == 0;
        return new(strictCorrect && operationalCorrect, strictCorrectTurns, scenario.Turns.Count,
            strictCorrect, strictCorrectTurns, semanticCorrect, semanticCorrectTurns, operationalCorrect,
            missing, decoys, repeats);
    }
}
