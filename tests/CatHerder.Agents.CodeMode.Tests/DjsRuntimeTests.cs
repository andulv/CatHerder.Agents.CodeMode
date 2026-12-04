using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;
using Xunit;

namespace CatHerder.Agents.CodeMode.Tests;

public sealed class DjsRuntimeTests
{
    internal static string WasmPath()
    {
        var configured = Environment.GetEnvironmentVariable("DJS_WASM");
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "artifacts", "djs", "djs.wasm");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("Run bash scripts/fetch-djs.sh or set DJS_WASM.");
    }

    [Fact]
    public async Task StructuredRoundTrip()
    {
        using var runtime = new DjsRuntime(WasmPath());
        var result = await runtime.ExecuteAsync("""
            const r = await callHost("echo", { nested: [true, null, 3.5], name: "Bergen – 東京 🐈", long: "ø".repeat(300) });
            return { name: r.name, nested: r.nested, size: r.long.length };
            """, (name, args, _) =>
            {
                Assert.Equal("echo", name);
                Assert.Equal(300, args.GetProperty("long").GetString()!.Length);
                return ValueTask.FromResult(args);
            }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Bergen – 東京 🐈", result.GetProperty("name").GetString());
        Assert.Equal(3.5, result.GetProperty("nested")[2].GetDouble());
        Assert.Equal(300, result.GetProperty("size").GetInt32());
    }

    [Fact]
    public async Task ParallelCallsAreReallyOutstanding()
    {
        using var runtime = new DjsRuntime(WasmPath());
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var result = await runtime.ExecuteAsync("""
            return await Promise.all([callHost("echo", 20), callHost("echo", 22)]);
            """, async (_, args, ct) =>
            {
                if (Interlocked.Increment(ref entered) == 2) both.TrySetResult();
                await both.Task.WaitAsync(ct);
                return args;
            }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(20, result[0].GetInt32());
        Assert.Equal(22, result[1].GetInt32());
    }

    [Fact]
    public async Task ToolErrorsCanBeCaughtWithoutLeakingInternalDetails()
    {
        using var runtime = new DjsRuntime(WasmPath());
        var result = await runtime.ExecuteAsync("""
            try { await callHost("fail", {}); } catch (e) { return e.message; }
            """, (_, _, _) => throw new InvalidOperationException("internal secret"),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Host operation failed.", result.GetString());
    }

    [Fact]
    public async Task FreshVmAndNoAmbientHostAccess()
    {
        using var runtime = new DjsRuntime(WasmPath());
        await runtime.ExecuteAsync("globalThis.marker = 42;", cancellationToken: TestContext.Current.CancellationToken);
        var result = await runtime.ExecuteAsync("""
            return [typeof marker, typeof process, typeof require, typeof fetch];
            """, cancellationToken: TestContext.Current.CancellationToken);
        Assert.All(result.EnumerateArray(), x => Assert.Equal("undefined", x.GetString()));
    }

    [Fact]
    public async Task FuelLimit()
    {
        using var runtime = new DjsRuntime(WasmPath());
        var error = await Assert.ThrowsAsync<DjsException>(() => runtime.ExecuteAsync("while (true) {}",
            options: new() { Fuel = 10_000 }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(DjsErrorKind.Fuel, error.Kind);
    }

    [Fact]
    public async Task ManyHostCallsAreNotLimited()
    {
        // Beyond the removed limits (100 per script, 16 at once): fuel and the deadline bound scripts.
        using var runtime = new DjsRuntime(WasmPath());
        var peak = 0;
        var inFlight = 0;
        var result = await runtime.ExecuteAsync("""
            let sum = 0;
            for (let i = 0; i < 150; i++) sum += await callHost("echo", 1);
            const parallel = await Promise.all(Array.from({ length: 64 }, () => callHost("echo", 1)));
            return sum + parallel.length;
            """, async (_, args, _) =>
            {
                var now = Interlocked.Increment(ref inFlight);
                InterlockedMax(ref peak, now);
                await Task.Delay(5);
                Interlocked.Decrement(ref inFlight);
                return args;
            }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(214, result.GetInt32());
        Assert.True(peak > 16, $"peak concurrency {peak}");
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value &&
            Interlocked.CompareExchange(ref target, value, current) != current) { }
    }

    [Fact]
    public async Task CancellationWhileAwaitingHost()
    {
        using var runtime = new DjsRuntime(WasmPath());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = runtime.ExecuteAsync("await callHost('wait', null);", async (_, _, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return default;
        }, cancellationToken: cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }
}
