using System.Diagnostics;
using System.Text.Json;
using CatHerder.Agents.CodeMode;
using CatHerder.Agents.CodeMode.Djs;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace MafBenchmark;

public sealed record BenchmarkAnswer(string Answer, TurnScore Score);
public sealed record BenchmarkResult(string Scenario, string Mode, int Repetition, int CatalogueSize,
    CaseScore Score, int ModelRequests, long? InputTokens, long? OutputTokens, long ModelVisibleToolResultChars,
    int LocalToolCalls, int PeakConcurrency, double Seconds, string[] Calls,
    IReadOnlyList<BenchmarkAnswer> Answers, string? Error);

public static class BenchmarkRunner
{
    // The 24-call benchmark intentionally permits a larger batch than the production default.
    public static CodeModeOptions Options { get; } = new()
    {
        Runtime = new DjsOptions { MaxConcurrentHostCalls = 32 }
    };

    public static async Task<BenchmarkResult> RunAsync(string scenarioName, CodeModeMode mode, int repetition,
        DjsRuntime? runtime, IChatClient client, bool verbose, int maxRequests, CancellationToken cancellationToken)
    {
        var scenario = Scenarios.Create(scenarioName);
        // Off exposes the exact same complete catalogue, including deferred tools.
        // No dynamic discovery middleware is used in the baseline.
        var tools = mode == CodeModeMode.Off
            ? scenario.Tools.Select(t => (AITool)t.Function).ToList()
            : CodeModeFunction.CreateLoadout(runtime!, scenario.Tools, CodeModeFunction.InvokeDirectAsync, mode,
                Options, new CodeModeSession()).ToList();
        using var tracing = new BenchmarkChatClient(client, verbose, maxRequests);
        var agent = new ChatClientAgent(tracing,
            instructions: "You are evaluating synthetic local tools. Follow the user's task. Return only the requested JSON value. Use actual tool results.",
            name: "BenchmarkAgent", tools: tools);
        var answers = new List<BenchmarkAnswer>();
        string? error = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var watch = Stopwatch.StartNew();
        try
        {
            var session = await agent.CreateSessionAsync(cancellationToken: timeout.Token);
            foreach (var turn in scenario.Turns)
            {
                var response = await agent.RunAsync(turn.Prompt, session, cancellationToken: timeout.Token);
                var answer = response.Text ?? "";
                answers.Add(new(answer, BenchmarkScoring.ScoreTurn(answer, turn.ExpectedJson)));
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
        return new(scenarioName, mode.ToString(), repetition, scenario.Tools.Count,
            BenchmarkScoring.Score(scenario, answers.Select(a => a.Score).ToArray()),
            tracing.Requests, tracing.InputTokens, tracing.OutputTokens, tracing.ResultChars,
            calls.Length, scenario.Ledger.PeakConcurrency, watch.Elapsed.TotalSeconds, calls, answers, error);
    }

    // Execute a known-correct script through the actual AIFunction adapter, without a model.
    public static async Task<(BenchmarkCase Case, CaseScore Score, string[] Outputs)> RunReferenceAsync(
        string name, DjsRuntime runtime, CancellationToken cancellationToken = default)
    {
        var scenario = Scenarios.Create(name);
        var function = new CodeModeFunction(runtime, scenario.Tools, CodeModeFunction.InvokeDirectAsync,
            Options, new CodeModeSession());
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
                : new(false, "Reference script failed."));
        }
        return (scenario, BenchmarkScoring.Score(scenario, scores), outputs.ToArray());
    }
}

internal sealed class BenchmarkChatClient(IChatClient inner, bool verbose, int maxRequests) : DelegatingChatClient(inner)
{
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
        Requests++;
        foreach (var result in snapshot.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
        {
            var value = result.Result is string s ? s : JsonSerializer.Serialize(result.Result);
            ResultChars += value.Length;
            if (verbose) Console.WriteLine($"[request {Requests}] result ({value.Length} chars): " +
                (value.Length <= 1000 ? value : value[..1000] + " ..."));
        }
        var response = await base.GetResponseAsync(snapshot, options, cancellationToken);
        InputTokens += response.Usage?.InputTokenCount;
        OutputTokens += response.Usage?.OutputTokenCount;
        if (verbose)
            foreach (var call in response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
            {
                Console.WriteLine($"[request {Requests}] {call.Name}");
                if (call.Name == "codemode" && call.Arguments?.TryGetValue("code", out var code) == true)
                    Console.WriteLine(code is JsonElement { ValueKind: JsonValueKind.String } json ? json.GetString() : code);
                else Console.WriteLine(JsonSerializer.Serialize(call.Arguments));
            }
        return response;
    }
}
