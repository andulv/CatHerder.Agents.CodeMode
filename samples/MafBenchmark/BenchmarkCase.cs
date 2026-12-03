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

public sealed record TurnScore(bool Correct, string? Reason);
public sealed record CaseScore(bool Correct, int CorrectTurns, int TotalTurns, string[] MissingCalls, int DecoyCalls, int ProhibitedRepeatCalls);

public static class BenchmarkScoring
{
    public static TurnScore ScoreTurn(string answer, string expectedJson)
    {
        var s = answer.Trim();
        // Accept a single Markdown JSON fence, but not arbitrary prose or substring matches.
        if (s.StartsWith("```", StringComparison.Ordinal) && s.EndsWith("```", StringComparison.Ordinal))
        {
            var newline = s.IndexOf('\n');
            if (newline >= 0) s = s[(newline + 1)..^3].Trim();
        }
        try
        {
            using var actual = JsonDocument.Parse(s);
            using var expected = JsonDocument.Parse(expectedJson);
            return Equal(actual.RootElement, expected.RootElement)
                ? new(true, null) : new(false, "JSON differs from the expected result.");
        }
        catch (JsonException) { return new(false, "Answer is not a single valid JSON value."); }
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

    public static CaseScore Score(BenchmarkCase scenario, IReadOnlyList<TurnScore> turns)
    {
        var calls = scenario.Ledger.Calls;
        var missing = scenario.RequiredCalls.Except(calls, StringComparer.Ordinal).ToArray();
        var decoys = calls.Count(x => x.StartsWith("decoy:", StringComparison.Ordinal));
        var repeats = scenario.Name is "session" or "failures"
            ? calls.GroupBy(x => x).Sum(g => Math.Max(0, g.Count() - 1)) : 0;
        var correct = turns.Count(x => x.Correct);
        return new(correct == scenario.Turns.Count && turns.Count == scenario.Turns.Count && missing.Length == 0 && decoys == 0 && repeats == 0,
            correct, scenario.Turns.Count, missing, decoys, repeats);
    }
}
