using CatHerder.Agents.CodeMode.Djs;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace CatHerder.Agents.CodeMode.Tests;

public sealed class MafIntegrationTests
{
    [Fact]
    public async Task ChatClientAgentInvokesCodeModeAndOnlySeesSelectedOutput()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        using var client = new ScriptedChatClient();
        var read = AIFunctionFactory.Create((int id) => new
        {
            id, title = "Document " + id, internalDetail = "NOT_FOR_MODEL"
        }, "read", "Read a document.");
        var dispatches = 0;
        var tools = CodeModeFunction.CreateLoadout(runtime, [new(read)],
            async (function, nested, outer, ct) =>
            {
                Assert.Same(read, function);
                Interlocked.Increment(ref dispatches);
                return await function.InvokeAsync(nested, ct);
            }, CodeModeMode.Only);
        var agent = new ChatClientAgent(client, instructions: "Use codemode.", tools: tools.ToList());
        var response = await agent.RunAsync("Read two documents.", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Complete.", response.Text);
        Assert.Equal(2, dispatches);
        Assert.Equal(2, client.Requests);
        Assert.Contains("Document 1", client.ModelVisibleResult);
        Assert.Contains("Document 2", client.ModelVisibleResult);
        Assert.DoesNotContain("NOT_FOR_MODEL", client.ModelVisibleResult);
    }

    private sealed class ScriptedChatClient : IChatClient
    {
        public int Requests { get; private set; }
        public string ModelVisibleResult { get; private set; } = "";

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;
            if (Requests == 1)
            {
                Assert.Equal("codemode", Assert.Single(options!.Tools!).Name);
                var call = new FunctionCallContent("call-1", "codemode",
                    new Dictionary<string, object?>
                    {
                        ["code"] = """
                            const docs = await Promise.all([tools.read({id:1}), tools.read({id:2})]);
                            text(docs.map(x => x.title));
                            """
                    });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call]))
                {
                    FinishReason = ChatFinishReason.ToolCalls
                });
            }
            Assert.Equal(2, Requests);
            var result = Assert.Single(messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
            Assert.Equal("call-1", result.CallId);
            ModelVisibleResult = result.Result?.ToString() ?? "";
            Assert.Contains("Script completed", ModelVisibleResult);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Complete."))
            {
                FinishReason = ChatFinishReason.Stop
            });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }
}
