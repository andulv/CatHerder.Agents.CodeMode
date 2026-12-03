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
        var agentSession = await agent.CreateSessionAsync(cancellationToken: Ct);
        var turn = streaming ? Stream() : NonStreaming();
        try
        {
            await entered.Task.WaitAsync(Watchdog, Ct);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn.WaitAsync(Watchdog, Ct));
            await stopped.Task.WaitAsync(Watchdog, Ct);
            Assert.Equal(1, client.Requests);
            client.AllowNextTurn = true;
            var next = await agent.RunAsync("Next.", agentSession, cancellationToken: Ct);
            Assert.Equal("Complete.", next.Text);
            Assert.Equal(3, client.Requests);
        }
        finally { await cancel.CancelAsync(); }

        async Task NonStreaming() => await agent.RunAsync("Run.", agentSession, cancellationToken: cancel.Token);
        async Task Stream()
        {
            await foreach (var _ in agent.RunStreamingAsync("Run.", agentSession, cancellationToken: cancel.Token)) { }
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

    [Theory]
    [InlineData("exit();", true)]
    [InlineData("return 42;", true)]
    [InlineData("throw new Error('stop');", false)]
    public async Task GuestTerminationCancelsAbandonedCalls(string ending, bool success)
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, [new("wait", "Wait")]);
        var stopped = Signal();
        var started = Signal();
        var result = await sandbox.ExecuteAsync("tools.wait({}); " + ending, async (_, _, ct) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return default; }
            finally { stopped.TrySetResult(); }
        }, cancellationToken: Ct);
        Assert.Equal(success, result.Ok);
        if (!success) Assert.Equal(DjsErrorKind.Script, result.Error!.Kind);
        await started.Task.WaitAsync(Watchdog, Ct);
        await stopped.Task.WaitAsync(Watchdog, Ct);
    }

    [Fact]
    public async Task ToolLocalCancellationIsRecoverable()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, [new("local", "Local cancellation")]);
        var result = await sandbox.ExecuteAsync("""
            const r = await Promise.allSettled([tools.local({}), tools.local({})]);
            return r.map(x=>x.status);
            """, (_, _, _) => ValueTask.FromCanceled<JsonElement>(new CancellationToken(true)), cancellationToken: Ct);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.All(result.Value!.Value.EnumerateArray(), x => Assert.Equal("rejected", x.GetString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThrowingToolCancellationCallbackDoesNotReplaceOutcome(bool timeout)
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var entered = Signal();
        var release = Signal();
        var ended = Signal();
        var callback = Signal();
        // The asynchronous tool ignores cancellation except for a throwing callback.
        // Release it explicitly after verifying the guest has terminated.
        var execution = runtime.ExecuteAsync("return await callHost('wait', null);", async (_, _, ct) =>
        {
            using var registration = ct.Register(() =>
            {
                callback.TrySetResult();
                throw new InvalidOperationException("private callback failure");
            });
            entered.TrySetResult();
            try { await release.Task; return JsonSerializer.SerializeToElement(1); }
            finally { ended.TrySetResult(); }
        }, new() { Timeout = timeout ? TimeSpan.FromSeconds(2) : Watchdog }, caller.Token);
        try
        {
            await entered.Task.WaitAsync(Watchdog, Ct);
            if (timeout)
            {
                var error = await Assert.ThrowsAsync<DjsException>(() => execution.WaitAsync(Watchdog, Ct));
                Assert.Equal(DjsErrorKind.Timeout, error.Kind);
            }
            else
            {
                await caller.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.WaitAsync(Watchdog, Ct));
            }
            await callback.Task.WaitAsync(Watchdog, Ct);
            Assert.False(ended.Task.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await ended.Task.WaitAsync(Watchdog, Ct);
        }
        Assert.Equal(42, (await runtime.ExecuteAsync("return 42;", cancellationToken: Ct)).GetInt32());
    }

    [Fact]
    public async Task ThrowingCallbackOnNormalReturnDoesNotReplaceSuccess()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var callback = Signal();
        var release = Signal();
        var ended = Signal();
        try
        {
            var value = await runtime.ExecuteAsync("callHost('wait',null); return 42;", async (_, _, ct) =>
            {
                using var registration = ct.Register(() =>
                {
                    callback.TrySetResult();
                    throw new InvalidOperationException("private callback failure");
                });
                try { await release.Task; return JsonSerializer.SerializeToElement(0); }
                finally { ended.TrySetResult(); }
            }, cancellationToken: Ct);
            Assert.Equal(42, value.GetInt32());
            await callback.Task.WaitAsync(Watchdog, Ct);
        }
        finally
        {
            release.TrySetResult();
            await ended.Task.WaitAsync(Watchdog, Ct);
        }
    }

    private sealed class CancellationClient(string code) : IChatClient
    {
        public int Requests { get; private set; }
        public bool AllowNextTurn { get; set; }

        private FunctionCallContent Call() => new(Requests == 1 ? "cancel-test" : "next-test", "codemode",
            new Dictionary<string, object?> { ["code"] = Requests == 1 ? code : "return 42;" });

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;
            if (Requests > 1) Assert.True(AllowNextTurn);
            if (Requests == 3)
            {
                var result = Assert.Single(messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
                    .Where(x => x.CallId == "next-test"));
                Assert.Contains("42", result.Result?.ToString());
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Complete."))
                    { FinishReason = ChatFinishReason.Stop });
            }
            Assert.InRange(Requests, 1, 2);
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
