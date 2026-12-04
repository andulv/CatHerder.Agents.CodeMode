using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;
using Xunit;

namespace CatHerder.Agents.CodeMode.Tests;

public sealed class CodeModeSandboxTests
{
    private static readonly CodeModeTool SearchTool = new("search-docs", "Search project documents",
        JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}"""),
        Namespace: "docs", Deferred: true);
    private static readonly CodeModeTool ReadTool = new("read", "Read a document", Namespace: "docs");
    private static ValueTask<JsonElement> NoCalls(CodeModeTool _, JsonElement __, CancellationToken ___)
        => throw new InvalidOperationException("Unexpected tool call.");

    [Fact]
    public async Task PiStyleScriptDiscoversAndInvokesTools()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, [SearchTool, ReadTool]);
        Assert.DoesNotContain("Search project documents", sandbox.CreateDescription());
        var result = await sandbox.ExecuteAsync("""
            const hits = await searchTools("search documents", {namespace:"docs"});
            const decl = await describeTool(hits[0].name);
            const ns = await describeNamespace("docs");
            const docs = await tools.search_docs({query:"architecture"});
            const found = await Promise.all(docs.map(d => tools.read({id:d.id})));
            text(found.map(d => d.title));
            console.log("count", found.length);
            return [hits[0].name, decl.includes("query: string"), ns.tools.length, ALL_TOOLS.length];
            """, (tool, args, _) =>
            {
                if (tool.Name == "search-docs")
                {
                    Assert.Equal("architecture", args.GetProperty("query").GetString());
                    return ValueTask.FromResult(JsonSerializer.SerializeToElement(new[] { new { id = 1 }, new { id = 2 } }));
                }
                return ValueTask.FromResult(JsonSerializer.SerializeToElement(new
                {
                    title = "Document " + args.GetProperty("id").GetInt32(),
                    hidden = "This intermediate data must not enter model output."
                }));
            }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("search_docs", result.Value!.Value[0].GetString());
        Assert.True(result.Value.Value[1].GetBoolean());
        Assert.Equal(2, result.Value.Value[2].GetInt32());
        Assert.Equal(2, result.Value.Value[3].GetInt32());
        Assert.Equal("""["Document 1","Document 2"]""", result.Output[0].Text);
        Assert.Equal("count 2", result.Output[1].Text);
        Assert.DoesNotContain("intermediate data", result.FormatForModel());
    }

    [Fact]
    public void DescriptionListsToolsInOneBlockAndDescribesDiscoveryOnlyWhenSomethingIsUnlisted()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var listed = new CodeModeSandbox(runtime, [ReadTool with { Namespace = null }, new("write", "Write a document")]).CreateDescription();
        Assert.DoesNotContain("searchTools", listed);
        // The @options directive is accepted but not described: no model used it in ~200 live runs.
        Assert.DoesNotContain("@options", listed);
        Assert.Contains("Script-only tools", listed);
        // One declaration block for the group; each tool's description is a comment above its signature.
        // Both tools sit in the root group, so they share one block.
        Assert.Equal(1, listed.Split("declare const tools:").Length - 1);
        Assert.Contains("  // Read a document\n  read(args: unknown): Promise<unknown>;", listed);
        Assert.Contains("  // Write a document\n  write(args: unknown): Promise<unknown>;", listed);
        // The full declaration of one tool, as describeTool(name) returns it.
        Assert.Contains("```ts", SchemaDeclaration.Sample(ReadTool, "read"));

        Assert.Contains("searchTools", new CodeModeSandbox(runtime, [SearchTool, ReadTool]).CreateDescription());
        var overBudget = new CodeModeSandbox(runtime, [ReadTool with { Namespace = null }, new("other", new string('x', 400))],
            new() { InlineBudget = 20 }).CreateDescription();
        Assert.Contains("searchTools", overBudget);
        Assert.Contains("(some tools not listed)", overBudget);
    }

    [Fact]
    public async Task StoreIsTransactionalAndLoadReturnsACopy()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, []);
        var session = new CodeModeSession();
        var ct = TestContext.Current.CancellationToken;
        var first = await session.ExecuteAsync(sandbox, """
            store("counter", {n:1});
            const copy = load("counter");
            copy.n = 99;
            return load("counter").n;
            """, NoCalls, ct);
        Assert.True(first.Ok, first.Error?.Message);
        Assert.Equal(1, first.Value!.Value.GetInt32());

        var failed = await session.ExecuteAsync(sandbox, """
            store("counter", {n:2});
            text("before failure");
            throw new Error("stop");
            """, NoCalls, ct);
        Assert.False(failed.Ok);
        Assert.Equal("before failure", Assert.Single(failed.Output).Text);
        Assert.Empty(failed.StoreWrites.Set);

        var final = await session.ExecuteAsync(sandbox, """
            const n = load("counter").n;
            store("counter", undefined);
            return [n, typeof load("counter")];
            """, NoCalls, ct);
        Assert.True(final.Ok, final.Error?.Message);
        Assert.Equal(1, final.Value!.Value[0].GetInt32());
        Assert.Equal("undefined", final.Value.Value[1].GetString());
        Assert.Contains("counter", final.StoreWrites.Delete);
    }

    [Fact]
    public async Task ExitCannotBeCaughtAndPreservesWrites()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, []);
        var result = await sandbox.ExecuteAsync("""
            text("before");
            store("x", 7);
            try { exit(); } catch (e) { text("caught"); } finally { text("finally"); }
            text("after");
            """, NoCalls, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("before", Assert.Single(result.Output).Text);
        Assert.Null(result.Value);
        Assert.Equal(7, result.StoreWrites.Set["x"].GetInt32());
    }

    [Fact]
    public async Task UnauthorizedToolAndInternalBridgeAreNotVisible()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, [ReadTool]);
        var called = false;
        var result = await sandbox.ExecuteAsync("""
            return [typeof tools.secret, typeof await describeTool("secret"), typeof callHost,
                typeof signalHost, typeof __bridge, typeof __signal, typeof __data, typeof __input];
            """, (_, _, _) => { called = true; return ValueTask.FromResult(default(JsonElement)); },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.False(called);
        Assert.Equal("undefined", result.Value!.Value[0].GetString());
        Assert.Equal("undefined", result.Value.Value[1].GetString());
        Assert.All(result.Value.Value.EnumerateArray(), x => Assert.Equal("undefined", x.GetString()));
    }

    [Fact]
    public async Task OutputIsNotLimitedButTheModelSeesATruncatedResult()
    {
        // Beyond the removed limits (1,024 output items, 256k characters).
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, []);
        var result = await sandbox.ExecuteAsync("""
            for (let i = 0; i < 1500; i++) console.log("line", i);
            return "y".repeat(300000);
            """, NoCalls, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(1500, result.Output.Count);
        var model = result.FormatForModel();
        Assert.Equal(40_000, model.Length);
        Assert.Contains("[output truncated]", model);
    }

    [Fact]
    public async Task OptionsCannotRaiseHostDeadline()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, []);
        var result = await sandbox.ExecuteAsync("""
            // @options: {"max_output_tokens": 100, "timeout_ms": 60000}
            return "x".repeat(1000);
            """, NoCalls, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(400, result.ModelOutputChars);
        Assert.Contains("truncated", result.FormatForModel());
        Assert.True(result.FormatForModel().Length <= 400);
    }

    [Fact]
    public async Task CatalogueTravelsAsDataNotSource()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var tools = Enumerable.Range(0, 64).Select(i => new CodeModeTool("tool_" + i, new string('a', 512), Deferred: true));
        var sandbox = new CodeModeSandbox(runtime, tools, new() { Runtime = new() { MaxSourceBytes = 4096 } });
        var result = await sandbox.ExecuteAsync("return ALL_TOOLS.length;", NoCalls,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(64, result.Value!.Value.GetInt32());
    }

    [Fact]
    public async Task UnawaitedToolReceivesCancellationOnCompletion()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, [ReadTool]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = await sandbox.ExecuteAsync("tools.read({id:1}); return 42;", async (_, _, ct) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return default; }
            finally { stopped.TrySetResult(); }
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(42, result.Value!.Value.GetInt32());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void AliasCollisionRejected()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        Assert.Throws<ArgumentException>(() => new CodeModeSandbox(runtime, [SearchTool, SearchTool with { Name = "search_docs" }]));
    }
}

public sealed class DiscoveryResultTests
{
    [Fact]
    public async Task Search_results_carry_a_short_description_and_describeTool_the_full_declaration()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"id":{"string":{"type":"string"}}},"required":["id"]}""");
        var description = "Read a document by ID. " + new string('x', 400);
        var tools = new[] { new CodeModeTool("read-doc", description, schema, Namespace: "docs", Deferred: true) };
        var sandbox = new CodeModeSandbox(runtime, tools);
        var result = await sandbox.ExecuteAsync("""
            const hits = await searchTools("read document", { namespace: "docs" });
            return [hits[0].name, hits[0].description.length, (await describeTool("read_doc")).includes("declare const tools:")];
            """, (_, _, _) => throw new InvalidOperationException("Unexpected tool call."),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Ok, result.Error?.Message);
        var value = result.Value!.Value;
        Assert.Equal("read_doc", value[0].GetString());
        Assert.Equal(256 + 1, value[1].GetInt32()); // 256 characters and the ellipsis
        Assert.True(value[2].GetBoolean());
    }
}
