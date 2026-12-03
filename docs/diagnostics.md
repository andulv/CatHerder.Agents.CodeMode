# CodeMode diagnostics

CodeMode publishes standard .NET activities and metrics. The library does not install an exporter, write logs, or require an OpenTelemetry package. The application selects collection, sampling and export. The source and meter name is `CatHerder.Agents.CodeMode` (constants on `CodeModeDiagnostics`).

## Trace structure

Register the activity source and meter with the application's existing OpenTelemetry configuration:

```csharp
tracing.AddSource(CodeModeDiagnostics.ActivitySourceName);
metrics.AddMeter(CodeModeDiagnostics.MeterName);
```

These are calls on the host's existing OpenTelemetry builders. No OpenTelemetry dependency is required in CodeMode itself. An ActivityListener or MeterListener also works without OpenTelemetry.

A script running with a CodeModeSession has a session.wait span (gate acquisition) followed by a session.hold span (gate held). A script span contains a runtime span, which contains asynchronous host spans, which contain tool spans for authorized catalogue entries. The host/tool span stays active until that operation really returns, even if the runtime span has ended.

The operation names are fixed: script, runtime, host, tool, session.wait, session.hold. Outcomes are ok, error, cancelled, script_error, fuel, timeout, limit and sandbox_error. A script can succeed after catching a failed tool call. A host that ignores cancellation and later succeeds has outcome ok; do not treat it as cancelled merely because the guest ended.

## Metrics

| Instrument (prefix codemode.) | Type / unit | Meaning |
|---|---|---|
| operations.started | Counter, operations | Number of operations started |
| operations.completed | Counter, operations | Completions by actual outcome |
| operations.active | Observable gauge, operations | Process-wide active operations at collection time |
| operation.duration | Histogram, seconds | Elapsed wall time per operation |
| script.source.size | Histogram, bytes | UTF-8 source submitted to the high-level sandbox, including options line |
| script.catalogue.size | Histogram, tools | Number of authorized catalogue entries |
| script.output.size | Histogram, characters | Accepted output plus return value, before model formatting; images count as base64 characters |
| script.output.items | Histogram, items | Accepted output items plus return value |
| session.store.size | Histogram, characters | Key plus serialized JSON value lengths of committed state, after each gate hold |
| host.request.size / host.response.size | Histogram, characters | Serialized bridge envelopes; includes discovery calls and errors |
| runtime.vm.run.duration | Histogram, seconds | Sum of time in djs Run operations per execution, not CPU time |
| runtime.host.wait.duration | Histogram, seconds | Sum of time explicitly waiting for pending host calls per execution |
| runtime.fuel.used | Histogram, instructions | Reported djs fuel consumed in completed Run operations |
| runtime.wasm.memory.size | Histogram, bytes | Final WASM linear memory length before store disposal, when initialized |
| runtime.host.calls | Histogram, calls | Async bridge calls issued per execution |
| runtime.host.pending.peak | Histogram, calls | Peak size of pending bridge task dictionary, including completed but unsettled calls |
| runtime.host.outstanding_at_end | Histogram, calls | Incomplete bridge tasks immediately before cancellation in runtime finally |
| runtime.cancellation.callback_failures | Counter, events | Cancellation requests with one or more throwing tool callbacks; no exception payload |
| output.truncated | Counter, results | Model output formatting truncations; counts formatting calls, not unique scripts |

The first four instruments use the fixed operation label. Completion and duration also use the fixed outcome label. Other instruments have no labels. In particular, tool names, session IDs and trace IDs are not metric labels. Session measurements are not global stored-byte estimates.

## Use during hardening

- Observe active runtime/host/tool counts during concurrent executions and after cancellation. The active host count tracks bridge tasks until completion; it is not an admission limit.
- Compare peak pending calls with actual concurrent dispatcher operations. Pending includes already-completed calls waiting for VM settlement.
- Compare elapsed runtime, Run time and host wait time. These are wall-clock components; setup, compilation, serialization, synchronous host work and cleanup also take time.
- Monitor final WASM linear memory and djs fuel. Fuel is not Wasmtime fuel or CPU instructions. Linear memory is not process RSS, native committed memory, or live JavaScript heap usage. Use the host's process/.NET runtime metrics for RSS, CPU, GC and managed allocation.
- A cancellation-ignoring dispatcher can keep host/tool spans and active counts alive after script completion. No new cancellation or resource enforcement is introduced by this instrumentation.

## Data handling

Telemetry does not record source, tool arguments, result contents, console messages, stored keys/values, exception messages or stack traces. Spans include authorized catalogue tool names and fixed bridge operation categories. If your catalogue names contain tenant or private information, filter these span tags before exporting. Parent traces and their context are managed by the host. Use bounded sampling in production; instrumentation does not configure retention.

Synchronous control calls are included in runtime duration and output/store measurements, not emitted as individual spans. Invalid input rejected before script/runtime initialization may not produce resource histograms. Failed host calls are counted at the bridge independently of the containing script outcome.

## Verification

DiagnosticsTests use ActivityListener and MeterListener with no provider credentials. They check parent/child relationships, metrics, absence of payload tags, recovered tool errors, fuel classification, cancellation with an outstanding host call, session-gate cancellation, and committed store size.

Instrumentation is the first part of phase 3. Aggregate limits, backpressure, actual lifetime enforcement, hostile-script coverage, endurance measurements and packaging are separate tasks.
