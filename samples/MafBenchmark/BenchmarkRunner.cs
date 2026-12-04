using System.Diagnostics;
using System.Text.Json;
using CatHerder.Agents.CodeMode;
using CatHerder.Agents.CodeMode.Djs;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace MafBenchmark;

public sealed record BenchmarkAnswer(string Answer, TurnScore Score, TurnOperationalScore Operations);
public sealed record BenchmarkFunctionCall(string Name, string Arguments);
public sealed record BenchmarkFunctionResult(string Preview, int Length, bool IsError);
public sealed record BenchmarkRequestTrace(int Request, IReadOnlyList<BenchmarkFunctionCall> Calls,
    IReadOnlyList<BenchmarkFunctionResult> Results, long ModelVisibleResultChars);
public sealed record BenchmarkResult(string Scenario, string Mode, int Repetition, int CatalogueSize,
    CaseScore Score, int ModelRequests, long? InputTokens, long? OutputTokens, long ModelVisibleToolResultChars,
    int LocalToolCalls, int PeakConcurrency, double Seconds, string[] Calls,
    IReadOnlyList<BenchmarkAnswer> Answers, string? Error, IReadOnlyList<BenchmarkRequestTrace> Trace)
{
    public string Profile { get; init; } = "baseline";
    public string[] NestedDispatches { get; init; } = [];
    public int CodeModeDescriptionChars { get; init; }
    public int CodeModeDescriptionEstimatedTokens { get; init; }
    public long ToolDeclarationChars { get; init; }
    public long ToolDeclarationEstimatedTokens { get; init; }
    public int DirectModelCalls { get; init; }
    public int ScriptModelCalls { get; init; }
    public string[] UnavailableDirectCallAttempts { get; init; } = [];
}

public static class BenchmarkRunner
{
    // The 24-call benchmark intentionally permits a larger batch than the production default.
    public static CodeModeOptions Options { get; } = new()
    {
        Runtime = new DjsOptions { MaxConcurrentHostCalls = 32 }
    };

    public static async Task<BenchmarkResult> RunAsync(string scenarioName, string mode, int repetition,
        DjsRuntime? runtime, IChatClient client, bool verbose, int maxRequests, CancellationToken cancellationToken, string profile = "baseline")
    {
        var scenario = Scenarios.Create(scenarioName);
        var options = BenchmarkProfiles.Apply(Options, profile);
        var nested = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var direct = mode is "Off" or "OffConcurrent";
        var concurrent = mode is "OffConcurrent" or "On";
        // Both direct baselines expose the exact same complete catalogue, including deferred tools.
        // No dynamic discovery middleware is used in the baseline.
        var tools = direct
            ? scenario.Tools.Select(t => (AITool)t.Function).ToList()
            : CodeModeFunction.CreateLoadout(runtime!, scenario.Tools, (function, args, outer, ct) =>
                {
                    nested.Enqueue(function.Name);
                    return CodeModeFunction.InvokeDirectAsync(function, args, outer, ct);
                },
                Enum.Parse<CodeModeMode>(mode, true), options, new CodeModeSession()).ToList();
        var scriptChars = tools.OfType<CodeModeFunction>().Sum(t => t.Description.Length);
        // Adapter-independent estimate of declarations, not the provider's wire encoding.
        var declarationChars = tools.OfType<AIFunction>().Sum(t => (long)t.Name.Length + t.Description.Length +
            (t.JsonSchema.ValueKind == JsonValueKind.Undefined ? 0 : t.JsonSchema.GetRawText().Length));
        var visibleNames = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        using var tracing = new BenchmarkChatClient(client, verbose, maxRequests);
        var agent = new ChatClientAgent(tracing, new ChatClientAgentOptions
        {
            Name = "BenchmarkAgent",
            AllowConcurrentInvocation = concurrent,
            ChatOptions = new ChatOptions
            {
                Instructions = "You are evaluating synthetic local tools. Follow the user's task. Return only the requested JSON value. Use actual tool results.",
                Tools = tools
            }
        });
        var answers = new List<BenchmarkAnswer>();
        string? error = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var watch = Stopwatch.StartNew();
        try
        {
            var session = await agent.CreateSessionAsync(cancellationToken: timeout.Token);
            for (var turnIndex = 0; turnIndex < scenario.Turns.Count; turnIndex++)
            {
                var turn = scenario.Turns[turnIndex];
                var callOffset = scenario.Ledger.Calls.Length;
                var response = await agent.RunAsync(turn.Prompt, session, cancellationToken: timeout.Token);
                var answer = response.Text ?? "";
                var turnCalls = scenario.Ledger.Calls.Skip(callOffset).ToArray();
                answers.Add(new(answer, BenchmarkScoring.ScoreTurn(answer, turn.ExpectedJson),
                    BenchmarkScoring.ScoreTurnOperations(scenario, turnIndex, turnCalls)));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            // Avoid persisting provider request bodies, endpoint credentials or exception details.
            error = timeout.IsCancellationRequested ? "Benchmark deadline exceeded." : e.GetType().Name;
            if (verbose) Console.WriteLine("[error] " + error);
        }
        watch.Stop();
        var calls = scenario.Ledger.Calls;
        var modelCalls = tracing.Trace.SelectMany(t => t.Calls).ToArray();
        var unavailable = modelCalls.Where(c => !visibleNames.Contains(c.Name)).Select(c => c.Name).ToArray();
        var score = BenchmarkScoring.Score(scenario, answers.Select(a => a.Score).ToArray());
        if (unavailable.Length != 0) score = score with { Correct = false, OperationalCorrect = false };
        return new(scenarioName, mode.ToString(), repetition, scenario.Tools.Count,
            score,
            tracing.Requests, tracing.InputTokens, tracing.OutputTokens, tracing.ResultChars,
            calls.Length, scenario.Ledger.PeakConcurrency, watch.Elapsed.TotalSeconds, calls, answers, error,
            tracing.Trace)
        {
            Profile = profile,
            NestedDispatches = nested.ToArray(),
            CodeModeDescriptionChars = scriptChars,
            CodeModeDescriptionEstimatedTokens = (scriptChars + 3) / 4,
            ToolDeclarationChars = declarationChars,
            ToolDeclarationEstimatedTokens = (declarationChars + 3) / 4,
            DirectModelCalls = modelCalls.Count(c => c.Name != "codemode" && visibleNames.Contains(c.Name)),
            ScriptModelCalls = modelCalls.Count(c => c.Name == "codemode"),
            UnavailableDirectCallAttempts = unavailable
        };
    }

    // Execute a known-correct script through the actual AIFunction adapter, without a model.
    public static async Task<(BenchmarkCase Case, CaseScore Score, string[] Outputs)> RunReferenceAsync(
        string name, DjsRuntime runtime, CancellationToken cancellationToken = default, string profile = "baseline")
    {
        var scenario = Scenarios.Create(name);
        var function = new CodeModeFunction(runtime, scenario.Tools, CodeModeFunction.InvokeDirectAsync,
            BenchmarkProfiles.Apply(Options, profile), new CodeModeSession());
        var scores = new List<TurnScore>();
        var outputs = new List<string>();
        foreach (var turn in scenario.Turns)
        {
            var output = (string)(await function.InvokeAsync(new AIFunctionArguments
            {
                ["code"] = turn.ReferenceScript
            }, cancellationToken))!;
            outputs.Add(output);
            const string marker = "\nOutput:\n";
            var at = output.IndexOf(marker, StringComparison.Ordinal);
            scores.Add(output.StartsWith("Script completed", StringComparison.Ordinal) && at >= 0
                ? BenchmarkScoring.ScoreTurn(output[(at + marker.Length)..], turn.ExpectedJson)
                : new(false, "Reference script failed.", false, false, "Reference script failed."));
        }
        return (scenario, BenchmarkScoring.Score(scenario, scores), outputs.ToArray());
    }
}

internal sealed class BenchmarkChatClient(IChatClient inner, bool verbose, int maxRequests) : DelegatingChatClient(inner)
{
    private readonly List<BenchmarkRequestTrace> _trace = [];
    public IReadOnlyList<BenchmarkRequestTrace> Trace => _trace;
    public int Requests { get; private set; }
    public long? InputTokens { get; private set; } = 0;
    public long? OutputTokens { get; private set; } = 0;
    // Counts function result characters supplied to the adapter, including repeated history.
    // It is not a count of wire bytes or provider tokens.
    public long ResultChars { get; private set; }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (Requests >= maxRequests) throw new InvalidOperationException("Model request limit reached.");
        var snapshot = messages.ToArray();
        var request = ++Requests;
        var results = new List<BenchmarkFunctionResult>();
        long requestResultChars = 0;
        foreach (var result in snapshot.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
        {
            var value = result.Result is string s ? s : JsonSerializer.Serialize(result.Result);
            ResultChars += value.Length;
            requestResultChars += value.Length;
            results.Add(new(Preview(value), value.Length, result.Exception is not null));
            if (verbose) Console.WriteLine($"[request {request}] result ({value.Length} chars): " +
                (value.Length <= 1000 ? value : value[..1000] + " ..."));
        }
        var response = await base.GetResponseAsync(snapshot, options, cancellationToken);
        InputTokens += response.Usage?.InputTokenCount;
        OutputTokens += response.Usage?.OutputTokenCount;
        var modelCalls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToArray();
        var calls = modelCalls.Select(call => new BenchmarkFunctionCall(
            call.Name, JsonSerializer.Serialize(call.Arguments))).ToArray();
        _trace.Add(new(request, calls, results, requestResultChars));
        if (verbose)
            foreach (var call in modelCalls)
            {
                Console.WriteLine($"[request {request}] {call.Name}");
                if (call.Name == "codemode" && call.Arguments?.TryGetValue("code", out var code) == true)
                    Console.WriteLine(code is JsonElement { ValueKind: JsonValueKind.String } json ? json.GetString() : code);
                else Console.WriteLine(JsonSerializer.Serialize(call.Arguments));
            }
        return response;
    }

    private static string Preview(string value, int limit = 16_000) => value.Length <= limit
        ? value
        : value[..limit] + $"\n... [{value.Length - limit} characters omitted]";
}
