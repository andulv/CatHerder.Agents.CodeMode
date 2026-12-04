using CatHerder.Agents.CodeMode.Djs;
using MafBenchmark;
using Microsoft.Extensions.AI;
using Xunit;

namespace CatHerder.Agents.CodeMode.Tests;

public sealed class BenchmarkFixtureTests
{
    [Theory]
    [InlineData("orders")]
    [InlineData("discovery")]
    [InlineData("large-results")]
    [InlineData("dependencies")]
    [InlineData("parallel")]
    [InlineData("failures")]
    [InlineData("session")]
    [InlineData("small")]
    [InlineData("search-fetch")]
    public async Task ReferenceScriptPassesOracle(string name)
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var result = await BenchmarkRunner.RunReferenceAsync(name, runtime, TestContext.Current.CancellationToken);
        Assert.True(result.Score.Correct, string.Join("\n", result.Outputs));
        if (name == "parallel") Assert.True(result.Case.Ledger.PeakConcurrency > 1);
        if (name == "discovery") Assert.Equal(100, result.Case.Tools.Count);
    }

    [Theory]
    [InlineData("{\"a\":1,\"b\":[2,3]}", true)]
    [InlineData("```json\n{\"b\":[2,3],\"a\":1.0}\n```", true)]
    [InlineData("{\"a\":1,\"b\":[3,2]}", false)]
    [InlineData("{\"a\":1,\"a\":1,\"b\":[2,3]}", false)]
    [InlineData("{\"a\":1,\"b\":[2,3],\"extra\":true}", false)]
    [InlineData("The answer is {\"a\":1,\"b\":[2,3]}", false)]
    public void ScoreChecksWholeJsonValue(string answer, bool expected)
        => Assert.Equal(expected, BenchmarkScoring.ScoreTurn(answer, """{"a":1,"b":[2,3]}""").Correct);

    [Fact]
    public void SessionOperationalCoverageIsTurnSpecific()
    {
        var scenario = Scenarios.Create("session");
        var first = BenchmarkScoring.ScoreTurnOperations(scenario, 0, ["session:calibration"]);
        var second = BenchmarkScoring.ScoreTurnOperations(scenario, 1, []);
        var retried = BenchmarkScoring.ScoreTurnOperations(scenario, 1, ["session:calibration"]);
        Assert.True(first.Correct);
        Assert.True(second.Correct);
        Assert.False(retried.Correct);
        Assert.Equal(1, retried.ProhibitedRepeatCalls);
    }

    [Fact]
    public async Task ConcurrentDirectBaselineActuallyOverlapsCalls()
    {
        using var serialClient = new ParallelBenchmarkChatClient();
        var serial = await BenchmarkRunner.RunAsync("parallel", "Off", 1, null,
            serialClient, false, 10, TestContext.Current.CancellationToken);
        Assert.True(serial.Score.Correct);
        Assert.Equal(1, serial.PeakConcurrency);

        using var concurrentClient = new ParallelBenchmarkChatClient();
        var concurrent = await BenchmarkRunner.RunAsync("parallel", "OffConcurrent", 1, null,
            concurrentClient, false, 10, TestContext.Current.CancellationToken);
        Assert.True(concurrent.Score.Correct);
        Assert.True(concurrent.PeakConcurrency > 1);
    }

    [Fact]
    public void SemanticScoreAcceptsProseAroundOneUnambiguousJsonValue()
    {
        var score = BenchmarkScoring.ScoreTurn("""
            Found the answer.
            ```json
            {"a":1,"b":[2,3]}
            ```
            """, """{"a":1,"b":[2,3]}""");
        Assert.False(score.Correct);
        Assert.False(score.FormatCompliant);
        Assert.True(score.SemanticCorrect);
    }

    [Fact]
    public void SemanticScoreRejectsIncorrectAndAmbiguousAnswers()
    {
        var expected = """{"a":1,"b":[2,3]}""";
        Assert.False(BenchmarkScoring.ScoreTurn("The result is {\"a\":2,\"b\":[2,3]}", expected).SemanticCorrect);
        Assert.False(BenchmarkScoring.ScoreTurn("Maybe {\"a\":1,\"b\":[2,3]} or {\"a\":2,\"b\":[2,3]}", expected).SemanticCorrect);
    }

    [Fact]
    public void CorrectAnswerWithoutToolCallsFailsOperationally()
    {
        var scenario = Scenarios.Create("dependencies");
        var turn = BenchmarkScoring.ScoreTurn(scenario.Turns[0].ExpectedJson, scenario.Turns[0].ExpectedJson);
        var score = BenchmarkScoring.Score(scenario, [turn]);
        Assert.True(score.StrictAnswerCorrect);
        Assert.True(score.SemanticCorrect);
        Assert.False(score.OperationalCorrect);
        Assert.False(score.Correct);
        Assert.Equal(4, score.MissingCalls.Length);
    }

    [Fact]
    public void DecoyInvocationFailsOperationallyEvenWithCorrectAnswer()
    {
        var scenario = Scenarios.Create("discovery");
        foreach (var call in scenario.RequiredCalls) scenario.Ledger.Mark(call);
        scenario.Ledger.Mark("decoy:0");
        var turn = BenchmarkScoring.ScoreTurn(scenario.Turns[0].ExpectedJson, scenario.Turns[0].ExpectedJson);
        var score = BenchmarkScoring.Score(scenario, [turn]);
        Assert.True(score.StrictAnswerCorrect);
        Assert.False(score.OperationalCorrect);
        Assert.False(score.Correct);
    }

    [Fact]
    public void CompareUsesConcurrentBaselineAndRotatesAllModes()
    {
        Assert.Equal(new[] { "OffConcurrent", "On", "Only", "Off" }, BenchmarkModes.ForRun("compare", 1));
        Assert.Equal(new[] { "On", "Only", "Off", "OffConcurrent" }, BenchmarkModes.ForRun("compare", 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnModeTracksDirectAndScriptRoutesAndRejectsUnavailableCalls(bool invalid)
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        using var client = new MixedClient(invalid);
        var result = await BenchmarkRunner.RunAsync("search-fetch", "On", 1, runtime, client,
            false, 8, TestContext.Current.CancellationToken);
        Assert.Equal(!invalid, result.Score.Correct);
        Assert.Equal(1, result.DirectModelCalls);
        Assert.Equal(1, result.ScriptModelCalls);
        Assert.Equal(new[] { "fetch_doc" }, result.NestedDispatches);
        Assert.Equal(invalid ? new[] { "fetch_doc" } : Array.Empty<string>(), result.UnavailableDirectCallAttempts);
        Assert.True(result.CodeModeDescriptionChars > 0);
        Assert.True(result.ToolDeclarationChars > result.CodeModeDescriptionChars);
    }

    private sealed class MixedClient(bool invalid) : IChatClient
    {
        private int _requests;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var n = ++_requests;
            if (n == 1)
            {
                Assert.Contains(options!.Tools!, t => t.Name == "search_docs");
                Assert.DoesNotContain(options.Tools!, t => t.Name == "fetch_doc");
                return Task.FromResult(Call("search_docs", new() { ["query"] = "Orion release guide" }));
            }
            if (invalid && n == 2)
                return Task.FromResult(Call("fetch_doc", new() { ["id"] = "DOC-K9" }));
            if (n == (invalid ? 3 : 2))
                return Task.FromResult(Call("codemode", new() { ["code"] = "return await tools.fetch_doc({id:'DOC-K9'});" }));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                Scenarios.Create("search-fetch").Turns[0].ExpectedJson)) { FinishReason = ChatFinishReason.Stop });
            ChatResponse Call(string name, Dictionary<string, object?> args) =>
                new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c" + n, name, args)]))
                { FinishReason = ChatFinishReason.ToolCalls };
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }

    private sealed class ParallelBenchmarkChatClient : IChatClient
    {
        private int _requests;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _requests++;
            if (_requests == 1)
            {
                return Task.FromResult(ToolResponse(
                    new FunctionCallContent("list", "list_sensors", new Dictionary<string, object?>())));
            }
            if (_requests == 2)
            {
                var calls = Enumerable.Range(1, 24).Select(i =>
                    new FunctionCallContent("read-" + i, "read_sensor", new Dictionary<string, object?>
                    {
                        ["sensorId"] = $"S-{i:00}"
                    }));
                return Task.FromResult(ToolResponse([.. calls]));
            }
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                "{\"count\":24,\"sum\":2100,\"maxSensor\":\"S-24\",\"maxValue\":168}"))
            {
                FinishReason = ChatFinishReason.Stop
            });
        }

        private static ChatResponse ToolResponse(params FunctionCallContent[] calls) =>
            new(new ChatMessage(ChatRole.Assistant, [.. calls])) { FinishReason = ChatFinishReason.ToolCalls };

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }
}
