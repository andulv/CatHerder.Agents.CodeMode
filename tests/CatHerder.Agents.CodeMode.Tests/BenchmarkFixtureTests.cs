using CatHerder.Agents.CodeMode.Djs;
using MafBenchmark;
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
    public void CorrectAnswerWithoutToolCallsFails()
    {
        var scenario = Scenarios.Create("dependencies");
        var score = BenchmarkScoring.Score(scenario, [new(true, null)]);
        Assert.False(score.Correct);
        Assert.Equal(4, score.MissingCalls.Length);
    }

    [Fact]
    public void DecoyInvocationFailsEvenWithCorrectAnswer()
    {
        var scenario = Scenarios.Create("discovery");
        foreach (var call in scenario.RequiredCalls) scenario.Ledger.Mark(call);
        scenario.Ledger.Mark("decoy:0");
        Assert.False(BenchmarkScoring.Score(scenario, [new(true, null)]).Correct);
    }
}
