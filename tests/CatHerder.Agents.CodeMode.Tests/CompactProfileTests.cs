using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;
using MafBenchmark;
using Xunit;

namespace CatHerder.Agents.CodeMode.Tests;

public sealed class CompactProfileTests
{
    [Fact]
    public void GroupedDeclarationsKeepTypesGuidelinesAndNamespace()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var input = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}""");
        var output = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"count":{"type":"integer"}},"required":["count"]}""");
        var tools = Enumerable.Range(0, 5).Select(i => new CodeModeTool("read-" + i, "Read a record.", input, output,
            Namespace: "docs", NamespaceDescription: "Documents", Guidelines: ["Read once."])).ToArray();
        var baseline = new CodeModeSandbox(runtime, tools).CreateDescription();
        var combined = new CodeModeSandbox(runtime, tools, new() { CompactDeclarations = true }).CreateDescription();
        Assert.True(combined.Length < baseline.Length, $"combined {combined.Length} vs baseline {baseline.Length}");
        Assert.Equal(1, combined.Split("declare const tools:").Length - 1);
        Assert.Contains("## docs", combined);
        Assert.Contains("Read once.", combined);
        Assert.Contains("Native name: read-0", combined);
        Assert.Contains("read_0(args: { id: string; }): Promise<", combined);
        Assert.Contains("count: number", combined);
        var shortPrompt = new CodeModeSandbox(runtime, tools, new() { CompactInstructions = true }).CreateDescription();
        Assert.True(shortPrompt.Length < baseline.Length);
    }

    [Fact]
    public async Task CompactDiscoveryPreservesRankingAliasesAndFullDescribeTool()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}""");
        CodeModeTool[] tools = [new("read-doc", "Read a document by ID.", schema, Namespace:"docs", Deferred:true),
            new("read-order", "Read an order.", schema, Namespace:"orders", Deferred:true)];
        const string script = """
            const hits=await searchTools("read document",{namespace:"docs"});
            const full=await describeTool(hits[0].name);
            const ns=await describeNamespace("docs");
            const value=await tools.read_doc({id:"D1"});
            return {name:hits[0].name,description:hits[0].description,catalogue:JSON.stringify(ALL_TOOLS).length,full,ns:ns.tools,value};
            """;
        async Task<JsonElement> Run(bool compact)
        {
            var sandbox = new CodeModeSandbox(runtime, tools, new() { CompactDiscovery = compact });
            var result = await sandbox.ExecuteAsync(script, (tool,args,_) =>
            {
                Assert.Equal("read-doc", tool.Name);
                return ValueTask.FromResult(JsonSerializer.SerializeToElement(args.GetProperty("id").GetString()));
            }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Ok, result.Error?.Message);
            return result.Value!.Value;
        }
        var full = await Run(false);
        var compact = await Run(true);
        Assert.Equal("read_doc", compact.GetProperty("name").GetString());
        Assert.Equal(full.GetProperty("name").GetString(), compact.GetProperty("name").GetString());
        Assert.Equal(full.GetProperty("full").GetString(), compact.GetProperty("full").GetString());
        Assert.Contains("id: string", compact.GetProperty("full").GetString());
        Assert.Equal("Read a document by ID.", compact.GetProperty("description").GetString());
        Assert.True(compact.GetProperty("catalogue").GetInt32() < full.GetProperty("catalogue").GetInt32());
        Assert.Equal("D1", compact.GetProperty("value").GetString());
    }

    [Theory]
    [InlineData("orders", "compact")]
    [InlineData("discovery", "all")]
    [InlineData("search-fetch", "combined")]
    [InlineData("session", "short")]
    public async Task ProfileDoesNotChangeReferenceExecution(string scenario, string profile)
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var result = await BenchmarkRunner.RunReferenceAsync(scenario, runtime, TestContext.Current.CancellationToken, profile);
        Assert.True(result.Score.Correct, string.Join("\n", result.Outputs));
    }
}
