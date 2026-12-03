using System.Runtime.CompilerServices;
using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace CatHerder.Agents.CodeMode.Tests;

public sealed class CancellationLifecycleTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(15);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelMafTurnAndReuseRuntime(bool streaming)
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var client = new CancellationClient("await tools.wait({}); return 1;");
        var entered = Signal();
        var stopped = Signal();
        async Task<int> Wait(CancellationToken ct)
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return 0; }
            finally { stopped.TrySetResult(); }
        }
        var wait = AIFunctionFactory.Create((Func<CancellationToken, Task<int>>)Wait, "wait", "Wait for cancellation.");
        var function = new CodeModeFunction(runtime, [new(wait)], CodeModeFunction.InvokeDirectAsync,
            session: new CodeModeSession());
        var agent = new ChatClientAgent(client, tools: [function]);
        var turn = streaming ? Stream() : NonStreaming();
        try
        {
            await entered.Task.WaitAsync(Watchdog, Ct);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn.WaitAsync(Watchdog, Ct));
            await stopped.Task.WaitAsync(Watchdog, Ct);
            Assert.Equal(1, client.Requests);
            var next = await function.InvokeAsync(new() { ["code"] = "return 42;" }, Ct);
            Assert.Contains("42", Assert.IsType<string>(next));
        }
        finally { await cancel.CancelAsync(); }

        async Task NonStreaming() => await agent.RunAsync("Run.", cancellationToken: cancel.Token);
        async Task Stream()
        {
            await foreach (var _ in agent.RunStreamingAsync("Run.", cancellationToken: cancel.Token)) { }
        }
    }

    [Fact]
    public async Task PreCancelledInvocationDoesNotDispatch()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var calls = 0;
        var tool = AIFunctionFactory.Create(() => Interlocked.Increment(ref calls), "count", "Count.");
        var function = new CodeModeFunction(runtime, [new(tool)], CodeModeFunction.InvokeDirectAsync);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await function.InvokeAsync(new() { ["code"] = "return await tools.count({});" }, new CancellationToken(true)));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task CancelGuestCpuWorkAndKeepOtherExecutionUsable()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var ready = Signal();
        var run = Task.Run(() => runtime.ExecuteAsync("await callHost('ready',null); while(true) {}",
            (_, _, _) => { ready.TrySetResult(); return ValueTask.FromResult(JsonSerializer.SerializeToElement(0)); },
            new() { Fuel = int.MaxValue, WasmFuel = ulong.MaxValue, Timeout = Watchdog }, cancel.Token), Ct);
        try
        {
            await ready.Task.WaitAsync(Watchdog, Ct);
            // Allow the guest to resume its CPU loop. The ready signal proves the guest started,
            // not the exact instruction at which cancellation is observed.
            await Task.Delay(20, Ct);
            Assert.False(run.IsCompleted);
            Assert.Equal(42, (await runtime.ExecuteAsync("return 42;", cancellationToken: Ct)).GetInt32());
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Watchdog, Ct));
        }
        finally { await cancel.CancelAsync(); }
    }

    [Fact]
    public async Task CancelParallelCallsAndDiscardStagedWrites()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var sandbox = new CodeModeSandbox(runtime, [new("wait", "Wait")]);
        var session = new CodeModeSession();
        var entered = Signal();
        var stopped = Signal();
        int calls = 0, completions = 0;
        async ValueTask<JsonElement> Dispatch(CodeModeTool _, JsonElement __, CancellationToken ct)
        {
            if (Interlocked.Increment(ref calls) == 3) entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return default; }
            finally { if (Interlocked.Increment(ref completions) == 3) stopped.TrySetResult(); }
        }
        Assert.True((await session.ExecuteAsync(sandbox, "store('old',7);", Dispatch, Ct)).Ok);
        var run = session.ExecuteAsync(sandbox, """
            store('old',undefined); store('new',9);
            try { await Promise.all([tools.wait({}),tools.wait({}),tools.wait({})]); } catch(e) {}
            return await tools.wait({});
            """, Dispatch, cancel.Token);
        try
        {
            await entered.Task.WaitAsync(Watchdog, Ct);
            // A queued session execution must be cancellable without disturbing the holder.
            using var queuedCancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var queued = session.ExecuteAsync(sandbox, "return 99;", Dispatch, queuedCancel.Token);
            await queuedCancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(Watchdog, Ct));
            Assert.False(run.IsCompleted);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Watchdog, Ct));
            await stopped.Task.WaitAsync(Watchdog, Ct);
            Assert.Equal(3, calls);
            var next = await session.ExecuteAsync(sandbox, "return [load('old'),typeof load('new')];", Dispatch, Ct);
            Assert.True(next.Ok, next.Error?.Message);
            Assert.Equal(7, next.Value!.Value[0].GetInt32());
            Assert.Equal("undefined", next.Value.Value[1].GetString());
        }
        finally { await cancel.CancelAsync(); }
    }

    [Fact]
    public async Task CancelAtHostReturnDoesNotResumeGuest()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var calls = 0;
        var sandbox = new CodeModeSandbox(runtime, [new("stop", "Cancel")]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sandbox.ExecuteAsync("""
            await tools.stop({}); await tools.stop({}); return 42;
            """, (_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                cancel.Cancel();
                return ValueTask.FromResult(JsonSerializer.SerializeToElement(1));
            }, cancellationToken: cancel.Token));
        Assert.Equal(1, calls);
    }

    private sealed class CancellationClient(string code) : IChatClient
    {
        public int Requests { get; private set; }

        private FunctionCallContent Call() => new("cancel-test", "codemode",
            new Dictionary<string, object?> { ["code"] = code });

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;
            Assert.Equal(1, Requests);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [Call()]))
                { FinishReason = ChatFinishReason.ToolCalls });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;
            Assert.Equal(1, Requests);
            yield return new ChatResponseUpdate(ChatRole.Assistant, [Call()])
                { FinishReason = ChatFinishReason.ToolCalls };
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
