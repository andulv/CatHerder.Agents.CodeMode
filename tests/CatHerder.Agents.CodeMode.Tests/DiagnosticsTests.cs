using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;
using Xunit;

namespace CatHerder.Agents.CodeMode.Tests;

[CollectionDefinition("CodeMode diagnostics", DisableParallelization = true)]
public sealed class DiagnosticsCollection;

[Collection("CodeMode diagnostics")]
public sealed class DiagnosticsTests
{
    [Fact]
    public async Task CorrelatesScriptRuntimeHostAndToolWithoutPayloads()
    {
        using var capture = new Capture();
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, [new("echo", "Echo a value")]);
        var result = await sandbox.ExecuteAsync("""
            const value = await tools.echo({secret:"private-argument"});
            return value;
            """, (_, _, _) => ValueTask.FromResult(JsonSerializer.SerializeToElement("private-result")),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Ok, result.Error?.Message);
        var script = Assert.Single(capture.Spans.Where(x => x.OperationName == "codemode.script"));
        var vm = Assert.Single(capture.Spans.Where(x => x.OperationName == "codemode.runtime"));
        var host = Assert.Single(capture.Spans.Where(x => x.OperationName == "codemode.host"));
        var tool = Assert.Single(capture.Spans.Where(x => x.OperationName == "codemode.tool"));
        Assert.Equal(script.Id, vm.ParentId);
        Assert.Equal(vm.Id, host.ParentId);
        Assert.Equal(host.Id, tool.ParentId);
        Assert.Equal("echo", tool.GetTagItem("codemode.tool.name"));
        Assert.All(capture.Spans, span => Assert.Equal("ok", span.GetTagItem("codemode.outcome")));
        Assert.Equal(1, capture.Sum("codemode.runtime.host.calls"));
        Assert.Equal(1, capture.Sum("codemode.runtime.host.pending.peak"));
        Assert.Equal(0, capture.Sum("codemode.runtime.host.outstanding_at_end"));
        Assert.True(capture.Sum("codemode.runtime.wasm.memory.size") > 0);
        Assert.True(capture.Sum("codemode.runtime.fuel.used") > 0);
        Assert.Equal("private-result".Length, capture.Sum("codemode.script.output.size"));
        Assert.True(capture.Sum("codemode.host.request.size") > 0);
        Assert.True(capture.Sum("codemode.host.response.size") > 0);
        var tags = string.Join(" ", capture.Spans.SelectMany(x => x.TagObjects).Select(x => x.Value))
            + string.Join(" ", capture.Values.SelectMany(x => x.Tags).Select(x => x.Value));
        Assert.DoesNotContain("private-argument", tags);
        Assert.DoesNotContain("private-result", tags);
        Assert.Equal(0, capture.Active("runtime"));
        Assert.Equal(0, capture.Active("host"));
    }

    [Fact]
    public async Task HostFailureCanBeCaughtBySuccessfulScript()
    {
        using var capture = new Capture();
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, [new("fail", "Fail")]);
        var result = await sandbox.ExecuteAsync("""
            try { await tools.fail({}); } catch (e) { return "recovered"; }
            """, (_, _, _) => throw new InvalidOperationException("private-exception"),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Ok);
        Assert.Equal("error", Assert.Single(capture.Spans.Where(x => x.OperationName == "codemode.tool")).GetTagItem("codemode.outcome"));
        Assert.Equal("error", Assert.Single(capture.Spans.Where(x => x.OperationName == "codemode.host")).GetTagItem("codemode.outcome"));
        Assert.Equal("ok", Assert.Single(capture.Spans.Where(x => x.OperationName == "codemode.script")).GetTagItem("codemode.outcome"));
        Assert.DoesNotContain("private-exception", string.Join(" ", capture.Spans.SelectMany(x => x.TagObjects).Select(x => x.Value)));
    }

    [Fact]
    public async Task HostLifetimeOutlastsCancelledGuest()
    {
        using var capture = new Capture();
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.OnStopped = a => { if (a.OperationName == "codemode.host") hostStopped.TrySetResult(); };
        var task = runtime.ExecuteAsync("await callHost('wait', null);", async (_, _, _) =>
        {
            started.TrySetResult();
            await release.Task; // deliberately ignore cancellation
            return JsonSerializer.SerializeToElement(1);
        }, cancellationToken: cancel.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(1, capture.Active("runtime"));
            Assert.Equal(1, capture.Active("host"));
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.Equal(0, capture.Active("runtime"));
            Assert.Equal(1, capture.Active("host"));
            Assert.Equal(1, capture.Sum("codemode.runtime.host.outstanding_at_end"));
            Assert.Equal("cancelled", Assert.Single(capture.Spans.Where(x => x.OperationName == "codemode.runtime")).GetTagItem("codemode.outcome"));
        }
        finally
        {
            release.TrySetResult();
            await hostStopped.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        Assert.Equal(0, capture.Active("host"));
    }

    [Fact]
    public async Task FuelLimitIsClassified()
    {
        using var capture = new Capture();
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var error = await Assert.ThrowsAsync<DjsException>(() => runtime.ExecuteAsync("while (true) {}",
            options: new() { Fuel = 10_000 }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(DjsErrorKind.Fuel, error.Kind);
        Assert.Equal("fuel", Assert.Single(capture.Spans.Where(x => x.OperationName == "codemode.runtime")).GetTagItem("codemode.outcome"));
        Assert.Equal(0, capture.Active("runtime"));
    }

    [Fact]
    public async Task SessionWaitAndStoreSizeAreMeasured()
    {
        using var capture = new Capture();
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, [new("hold", "Hold")]);
        var session = new CodeModeSession();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask<JsonElement> Dispatch(CodeModeTool _, JsonElement __, CancellationToken ct)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return JsonSerializer.SerializeToElement(7);
        }
        var first = session.ExecuteAsync(sandbox, "store('x', await tools.hold({}));", Dispatch, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var second = session.ExecuteAsync(sandbox, "return load('x');", Dispatch, cancel.Token);
        try
        {
            Assert.Equal(1, capture.Active("session.wait"));
            Assert.Equal(1, capture.Active("session.hold"));
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        }
        finally { release.TrySetResult(); }
        Assert.True((await first).Ok);
        Assert.Equal(2, capture.Sum("codemode.session.store.size"));
        Assert.Equal(0, capture.Active("session.wait"));
        Assert.Equal(0, capture.Active("session.hold"));
        Assert.Contains(capture.Spans, x => x.OperationName == "codemode.session.wait" && Equals(x.GetTagItem("codemode.outcome"), "cancelled"));
    }

    [Fact]
    public async Task CancellationBetweenScriptSuccessAndSessionCommitDiscardsWrites()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var sandbox = new CodeModeSandbox(runtime, []);
        var session = new CodeModeSession();
        var ct = TestContext.Current.CancellationToken;
        static ValueTask<JsonElement> NoCalls(CodeModeTool _, JsonElement __, CancellationToken ___)
            => throw new InvalidOperationException("Unexpected call.");
        Assert.True((await session.ExecuteAsync(sandbox, "store('old',7);", NoCalls, ct)).Ok);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var capture = new Capture();
        // The script activity stops after successful script completion but before the
        // session receives the result. This is a deterministic commit-boundary trigger.
        capture.OnStopped = a =>
        {
            if (a.OperationName == "codemode.script") cancel.Cancel();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.ExecuteAsync(sandbox, "store('old',undefined); store('new',9);", NoCalls, cancel.Token));
        capture.OnStopped = null;
        var next = await session.ExecuteAsync(sandbox, "return [load('old'),typeof load('new')];", NoCalls, ct);
        Assert.True(next.Ok, next.Error?.Message);
        Assert.Equal(7, next.Value!.Value[0].GetInt32());
        Assert.Equal("undefined", next.Value.Value[1].GetString());
    }

    private sealed class Capture : IDisposable
    {
        internal sealed record Value(string Name, double Number, KeyValuePair<string, object?>[] Tags);
        public ConcurrentQueue<Activity> Spans { get; } = new();
        public ConcurrentQueue<Value> Values { get; } = new();
        public Action<Activity>? OnStopped { get; set; }
        private readonly ActivityListener _activities;
        private readonly MeterListener _meter;

        public Capture()
        {
            _activities = new()
            {
                ShouldListenTo = source => source.Name == CodeModeDiagnostics.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => { Spans.Enqueue(activity); OnStopped?.Invoke(activity); }
            };
            ActivitySource.AddActivityListener(_activities);
            _meter = new()
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == CodeModeDiagnostics.MeterName) listener.EnableMeasurementEvents(instrument);
                }
            };
            _meter.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Values.Enqueue(new(instrument.Name, value, tags.ToArray())));
            _meter.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Values.Enqueue(new(instrument.Name, value, tags.ToArray())));
            _meter.Start();
        }

        public double Sum(string name) => Values.Where(x => x.Name == name).Sum(x => x.Number);
        public double Active(string operation)
        {
            _meter.RecordObservableInstruments();
            return Values.Last(x => x.Name == "codemode.operations.active" &&
                x.Tags.Any(t => t.Key == "operation" && Equals(t.Value, operation))).Number;
        }

        public void Dispose() { _meter.Dispose(); _activities.Dispose(); }
    }
}
