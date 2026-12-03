using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using Microsoft.Extensions.AI;
using Xunit;

namespace CatHerder.Agents.CodeMode.Tests;

public sealed class PiModelCompatibilityTests
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l9sAAAAASUVORK5CYII=";
    private static ValueTask<JsonElement> NoCalls(CodeModeTool _, JsonElement __, CancellationToken ___)
        => throw new InvalidOperationException("Unexpected tool call.");

    [Fact]
    public async Task DiscoveryMatchesNameSchemaNamespaceAndAliases()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var tools = new CodeModeTool[]
        {
            new("mcp__docs__thread_read", "Fetch a conversation.",
                JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"ticketId":{"type":"string","description":"Support issue identifier"}}}"""),
                Namespace: "dev-radius", NamespaceDescription: "Project documents", NamespaceInstructions: "Read first.",
                NamespaceAliases: ["docs"], Guidelines: ["Use stable IDs."]),
            new("unrelated", "Read thread thread thread thread", Namespace: "other"),
            new("deferred", "Search issue", Namespace: "dev-radius", Deferred: true, NamespaceAliases: ["docs"])
        };
        var sandbox = new CodeModeSandbox(runtime, tools);
        Assert.Contains("## dev-radius\nProject documents", sandbox.CreateDescription());
        Assert.DoesNotContain("### `deferred`", sandbox.CreateDescription());
        var result = await sandbox.ExecuteAsync("""
            const exact = await searchTools("thread_read");
            const schema = await searchTools("ticket identifier", {namespace:"docs"});
            const ns = await describeNamespace("dev_radius");
            return [exact[0].name, schema[0].name, ns, await describeTool("mcp__docs__thread_read")];
            """, NoCalls, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Ok, result.Error?.Message);
        var value = result.Value!.Value;
        Assert.Equal("mcp__docs__thread_read", value[0].GetString());
        Assert.Equal("mcp__docs__thread_read", value[1].GetString());
        Assert.Equal("Project documents", value[2].GetProperty("description").GetString());
        Assert.Equal("Read first.", value[2].GetProperty("instructions").GetString());
        Assert.Equal(2, value[2].GetProperty("tools").GetArrayLength());
        Assert.Contains("- Use stable IDs.", value[3].GetString());
    }

    [Fact]
    public async Task ImageIsMultimodalContentNotBase64Text()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var fn = new CodeModeFunction(runtime, [], CodeModeFunction.InvokeDirectAsync,
            new() { EnableImages = true });
        Assert.Contains("image(dataUrlOrImageBlock)", fn.Description);
        var result = await fn.InvokeAsync(new()
        {
            ["code"] = $"text('before'); image({{type:'image',data:'{Png}',mimeType:'image/jpeg'}}); text('after');"
        }, TestContext.Current.CancellationToken);
        var content = Assert.IsAssignableFrom<IReadOnlyList<AIContent>>(result);
        var image = Assert.Single(content.OfType<DataContent>());
        Assert.Equal("image/png", image.MediaType);
        Assert.Equal(Convert.FromBase64String(Png), image.Data.ToArray());
        Assert.DoesNotContain(Png, string.Join("\n", content.OfType<TextContent>().Select(t => t.Text)));
        Assert.Contains("==> text 2/2 <==", string.Join("\n", content.OfType<TextContent>().Select(t => t.Text)));
    }

    [Fact]
    public async Task ImageRejectsRemoteAndBadData()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, [], new() { EnableImages = true });
        var result = await sandbox.ExecuteAsync("""
            for (const x of ["https://example.com/image.png", "data:image/png;base64,abcd"]) {
                try { image(x); } catch (e) { text(e.message); }
            }
            """, NoCalls, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(2, result.Output.Count);
        Assert.Contains("Remote image URLs", result.Output[0].Text);
        Assert.Contains("Unsupported image format", result.Output[1].Text);
        Assert.All(result.Output, x => Assert.Null(x.Image));
    }

    [Fact]
    public async Task ImagesAreOptIn()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, []);
        Assert.DoesNotContain("image(dataUrlOrImageBlock)", sandbox.CreateDescription());
        var result = await sandbox.ExecuteAsync("return typeof image;", NoCalls,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("undefined", result.Value!.Value.GetString());
    }

    [Fact]
    public async Task GlobalsAreVisibleThroughGlobalThisAndEval()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, []);
        var result = await sandbox.ExecuteAsync("""
            globalThis.text(NaN);
            text(Infinity);
            text(undefined);
            console.log("error", new Error("message"));
            globalThis.store("x", 1);
            return [globalThis.load("x"), eval("typeof ALL_TOOLS"), typeof globalThis.__bridge];
            """, NoCalls, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("NaN", result.Output[0].Text);
        Assert.Equal("Infinity", result.Output[1].Text);
        Assert.Equal("undefined", result.Output[2].Text);
        Assert.Contains("message", result.Output[3].Text);
        Assert.Equal(1, result.Value!.Value[0].GetInt32());
        Assert.Equal("object", result.Value.Value[1].GetString());
        Assert.Equal("undefined", result.Value.Value[2].GetString());
    }

    [Fact]
    public async Task FailureReportsCompletedCallsWithoutTheirArgumentsOrResults()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, [new("read", "Read a document")]);
        var result = await sandbox.ExecuteAsync("""
            await tools.read({id:"private-argument"});
            throw new Error("stop");
            """, (_, _, _) => ValueTask.FromResult(JsonSerializer.SerializeToElement("private-result")),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.Contains("read (ok)", result.FormatForModel());
        Assert.DoesNotContain("private-argument", result.FormatForModel());
        Assert.DoesNotContain("private-result", result.FormatForModel());
    }

    [Fact]
    public async Task ImagesPassThroughMafAgentLoop()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        using var client = new ImageClient();
        var function = new CodeModeFunction(runtime, [], CodeModeFunction.InvokeDirectAsync,
            new() { EnableImages = true });
        var agent = new Microsoft.Agents.AI.ChatClientAgent(client, tools: [function]);
        var response = await agent.RunAsync("Show an image.", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Complete.", response.Text);
        Assert.Equal(2, client.Requests);
    }

    private sealed class ImageClient : IChatClient
    {
        public int Requests { get; private set; }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests++;
            if (Requests == 1)
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("image-test", "codemode", new Dictionary<string, object?>
                    { ["code"] = $"text('caption'); image('data:image/png;base64,{Png}');" })]))
                    { FinishReason = ChatFinishReason.ToolCalls });
            var result = Assert.Single(messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
            var contents = Assert.IsAssignableFrom<IEnumerable<AIContent>>(result.Result);
            Assert.Equal(Convert.FromBase64String(Png), Assert.Single(contents.OfType<DataContent>()).Data.ToArray());
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Complete."))
                { FinishReason = ChatFinishReason.Stop });
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }

    [Fact]
    public void OutputMatchesPiHeaderAndOrdering()
    {
        var result = new CodeModeResult(false, null, [new("one"), new("log", true), new("two")],
            new(new Dictionary<string, JsonElement>(), []), new(DjsErrorKind.Script, "Error: stop"),
            TimeSpan.FromSeconds(1.2));
        Assert.Equal("Script failed\nWall time 1.2 seconds\nOutput:\n==> text 1/2 <==\none\n==> text 2/2 <==\ntwo\n<console_output>\nlog\n</console_output>\nScript error:\nError: stop\n\nNo tool calls were made.",
            result.FormatForModel());
    }
}
