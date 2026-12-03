using System.Diagnostics;
using System.Diagnostics.Metrics;
using CatHerder.Agents.CodeMode.Djs;

namespace CatHerder.Agents.CodeMode;

/// <summary>Process-wide, opt-in .NET diagnostics. No exporter or logger is installed by the library.</summary>
public static class CodeModeDiagnostics
{
    public const string ActivitySourceName = "CatHerder.Agents.CodeMode";
    public const string MeterName = ActivitySourceName;

    private static readonly ActivitySource Source = new(ActivitySourceName);
    private static readonly Meter Meter = new(MeterName);
    private static readonly string[] Names = ["script", "runtime", "host", "tool", "session.wait", "session.hold"];
    private static readonly long[] Active = new long[Names.Length];

    private static readonly Counter<long> Started = Meter.CreateCounter<long>("codemode.operations.started", "{operation}");
    private static readonly Counter<long> Finished = Meter.CreateCounter<long>("codemode.operations.completed", "{operation}");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("codemode.operation.duration", "s");
    private static readonly ObservableGauge<long> ActiveGauge = Meter.CreateObservableGauge<long>(
        "codemode.operations.active", ObserveActive, "{operation}");

    internal static readonly Histogram<long> SourceBytes = Meter.CreateHistogram<long>("codemode.script.source.size", "By");
    internal static readonly Histogram<long> CatalogueSize = Meter.CreateHistogram<long>("codemode.script.catalogue.size", "{tool}");
    internal static readonly Histogram<long> OutputChars = Meter.CreateHistogram<long>("codemode.script.output.size", "{char}");
    internal static readonly Histogram<long> OutputItems = Meter.CreateHistogram<long>("codemode.script.output.items", "{item}");
    internal static readonly Histogram<long> StoreChars = Meter.CreateHistogram<long>("codemode.session.store.size", "{char}");
    internal static readonly Histogram<long> HostRequestChars = Meter.CreateHistogram<long>("codemode.host.request.size", "{char}");
    internal static readonly Histogram<long> HostResponseChars = Meter.CreateHistogram<long>("codemode.host.response.size", "{char}");
    internal static readonly Histogram<double> VmRunDuration = Meter.CreateHistogram<double>("codemode.runtime.vm.run.duration", "s");
    internal static readonly Histogram<double> HostWaitDuration = Meter.CreateHistogram<double>("codemode.runtime.host.wait.duration", "s");
    internal static readonly Histogram<long> FuelUsed = Meter.CreateHistogram<long>("codemode.runtime.fuel.used", "{instruction}");
    internal static readonly Histogram<long> WasmMemoryBytes = Meter.CreateHistogram<long>("codemode.runtime.wasm.memory.size", "By");
    internal static readonly Histogram<long> HostCallsIssued = Meter.CreateHistogram<long>("codemode.runtime.host.calls", "{call}");
    internal static readonly Histogram<long> PeakPending = Meter.CreateHistogram<long>("codemode.runtime.host.pending.peak", "{call}");
    internal static readonly Histogram<long> OutstandingAtEnd = Meter.CreateHistogram<long>("codemode.runtime.host.outstanding_at_end", "{call}");
    internal static readonly Counter<long> CancellationCallbackFailures = Meter.CreateCounter<long>("codemode.runtime.cancellation.callback_failures", "{event}");
    internal static readonly Counter<long> OutputTruncated = Meter.CreateCounter<long>("codemode.output.truncated", "{result}");

    internal enum Kind { Script, Runtime, Host, Tool, SessionWait, SessionHold }

    private static IEnumerable<Measurement<long>> ObserveActive()
    {
        for (var i = 0; i < Names.Length; i++)
            yield return new(Interlocked.Read(ref Active[i]), new KeyValuePair<string, object?>("operation", Names[i]));
    }

    internal static Operation Begin(Kind kind) => new(kind);

    internal static string Outcome(DjsErrorKind kind) => kind switch
    {
        DjsErrorKind.Script => "script_error",
        DjsErrorKind.Fuel => "fuel",
        DjsErrorKind.Timeout => "timeout",
        DjsErrorKind.Limit => "limit",
        _ => "sandbox_error"
    };

    // Each scope records its actual lifetime. In particular a host operation may
    // outlive the guest. Never use script completion as proof of host cancellation.
    internal sealed class Operation : IDisposable
    {
        private readonly Kind _kind;
        private readonly string _name;
        private readonly long _start;
        private readonly Activity? _activity;
        private string _outcome = "error";

        internal Operation(Kind kind)
        {
            _kind = kind;
            _name = Names[(int)kind];
            _start = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref Active[(int)kind]);
            _activity = Source.StartActivity("codemode." + _name, ActivityKind.Internal);
            Started.Add(1, new KeyValuePair<string, object?>("operation", _name));
        }

        internal void Success() => _outcome = "ok";
        internal void Fail(string outcome) => _outcome = outcome;
        internal void Tag(string key, object? value) => _activity?.SetTag(key, value);

        public void Dispose()
        {
            var seconds = Stopwatch.GetElapsedTime(_start).TotalSeconds;
            Interlocked.Decrement(ref Active[(int)_kind]);
            var tags = new TagList { { "operation", _name }, { "outcome", _outcome } };
            Finished.Add(1, tags);
            Duration.Record(seconds, tags);
            _activity?.SetTag("codemode.outcome", _outcome);
            _activity?.SetStatus(_outcome == "ok" ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
            _activity?.Dispose();
        }
    }
}
