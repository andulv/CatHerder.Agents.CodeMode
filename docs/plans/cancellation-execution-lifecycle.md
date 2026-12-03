# Cancellation and execution lifecycle

Status: planned. Tracking issue: [#2](https://github.com/andulv/CatHerder.Agents.CodeMode/issues/2).

## Objective

Cancel an agent turn promptly without affecting other turns or committing incomplete session state. Keep the guest lifetime separate from the lifetime of nested host operations. Use the existing diagnostics to measure behavior before and after each change.

## Current baseline

Reviewed at commit 8f877a0c9cec227dd265d2d25e366a5bb25e1dad.

- CodeModeFunction passes the invocation token to CodeModeSandbox or CodeModeSession and to the nested dispatcher.
- DjsRuntime links caller cancellation with its execution deadline. The guest checks djs_interrupt. Host wait uses WaitAsync with the linked token.
- CodeModeSession waits for its semaphore with the caller token and releases it in finally. It applies staged writes when the sandbox returns success.
- DjsRuntime requests cancellation on exit, but does not await unfinished host operations. Synchronous host invocation before the first asynchronous yield can block guest progress.
- Diagnostics distinguish runtime and host lifetimes. They do not enforce resource limits.
- Existing tests cover direct-runtime host-wait cancellation and session-gate cancellation. A dedicated MAF cancellation test is still necessary.

The implementation plan is organized by the current runtime-hardening work, not by the original prototype phase numbering.

## Tasks

### C1 — Cancel a user turn (P0, small, immediate value)

Deliver this task first.

1. Verify the actual MAF ChatClientAgent.RunAsync → AIFunction → CodeMode → dispatcher path with a scripted IChatClient. Use the actual runtime and a cooperative nested tool that waits for its token. Signal entry with TaskCompletionSource, cancel the caller token and check completion with a bounded watchdog.
2. Verify the streaming MAF path with a scripted streaming client. Confirm that enumeration terminates with cancellation and that the client is not asked for a subsequent model response.
3. Cover a token cancelled before invocation, cancellation during a guest CPU loop, a pending asynchronous tool call, several parallel calls, and a session-gate wait. Use a guest/dispatcher barrier and an independent cancellation trigger; do not use an arbitrary delay as proof that the operation has started.
4. Check that caller cancellation is propagated as OperationCanceledException, not a successful tool result or a script error supplied to the model. Check that no new work starts after cancellation is observed. A call already admitted at the cancellation boundary can still run; its token must be cancelled.
5. Check that another execution succeeds on the same runtime and that the session remains usable. Test cancellation of one execution while another independent execution continues.
6. Make small local fixes only where tests or code review establish a gap. Document CatHerder's responsibility to pass the same turn token through the agent API and application dispatcher.

Acceptance: cooperative cancellation works through both actual MAF agent APIs; no follow-up inference or new dispatch after cancellation is observed; the session gate is released. Record cancellation latency with existing diagnostics. Use a generous test watchdog, not a machine-specific millisecond SLA.

### C2 — Cancellation boundaries and session state (P0, small to medium)

- Check cancellation before expensive initialization, before admitting nested work, after guest runs, before settling results and before returning successful completion. Avoid reclassifying caller cancellation as script timeout or fuel failure when cancellation has already been observed.
- Review synchronous control calls and the complete/exit path for a success-after-cancel race.
- Define the commit point: check the caller token immediately before applying staged session writes while holding the session gate. If cancellation was observed before the commit point, discard writes; if the commit already happened, do not claim it was undone. Do not partially apply a transaction due to cancellation.
- Document equivalent obligations for hosts that manage CodeModeStoreWrites themselves.
- Verify rollback of staged sets/deletes, preservation of previous state, lock release and reuse. Use deterministic synchronization where possible to exercise the race.
- Treat external tool effects separately. Cancelling the turn does not undo an email, database write, or request already accepted by an external service.

Acceptance: clear documented precedence and commit semantics; deterministic tests. Do not introduce distributed transactions or new persistence abstractions.

### C3 — Timeout, exit and abandoned promises (P1, small to medium)

- Distinguish caller cancellation, script deadline, fuel exhaustion, explicit exit and a tool's own cancellation. If a tool fails independently, preserve the normal script-level recoverable error contract.
- Test a never-completing asynchronous tool against a short configured deadline; the guest must return without waiting indefinitely.
- Test exit(), normal return with pending promises, script failure with active siblings, and cancellation during Promise.all/Promise.allSettled.
- Verify cancellation requests reach unfinished operations on each termination path. Preserve the original failure classification and existing redacted model output.
- Review exceptions thrown by cancellation callbacks. Prevent cleanup failures from silently replacing the original execution outcome. Do not claim a bounded cancellation time for arbitrary blocking callbacks.

Acceptance: termination paths are reproducible, classified correctly and measured; no new script or session writes after termination.

### C4 — Outstanding host operations (P1, medium to large)

- Establish explicit ownership of admitted host tasks. Track tasks until actual completion, not just guest termination. Observe late failures and distinguish requested cancellation from actual completion.
- Review retention of invocation arguments, per-turn services, cancellation sources and user context after a guest stops. Do not let the application dispose a scope still in use without a documented lifetime contract.
- Decide how to expose remaining host operations or a bounded drain to the host without changing the model-facing response.
- Coordinate outstanding-operation accounting and admission with the separate aggregate resource/backpressure work. Lingering operations must continue to count against applicable limits.
- Evaluate synchronously blocking dispatchers and cancellation callbacks separately from asynchronous tasks. Do not hide them behind unbounded Task.Run calls or pretend to forcibly stop in-process .NET code.

Acceptance: an uncooperative asynchronous tool remains observable until it ends; late faults are handled; no false claim of termination, rollback or safe service disposal. Document cases requiring host isolation or cooperative tools.

### C5 — Runtime shutdown and disposal (P1, medium to large)

- Define running, stopping and disposed behavior. Reject new work once stopping begins.
- Cancel active guest executions and wait for their native execution resources to be released before disposing the shared engine/module.
- Specify a bounded drain policy for host operations that outlive guests; report unresolved operations without releasing application-owned dependencies prematurely.
- Test concurrent shutdown, repeated disposal and admission/shutdown races. Decide whether an explicit asynchronous shutdown or IAsyncDisposable is needed after reviewing existing API compatibility.

Acceptance: no native use-after-dispose; shutdown and resource ownership are documented and tested. A blocking host can prevent a clean drain; report this limitation rather than claiming unconditional shutdown.

### C6 — Lifecycle stress baseline (P2, medium)

- Reuse the deterministic fixtures and diagnostics. Exercise many sequential and concurrent executions, mixed cancellation/deadline/exit/failure, and shutdown.
- Record cancellation request-to-guest-completion latency, request-to-host-completion latency, outstanding operations after guest completion, active runtime/host/tool counts, session reuse, process memory, CPU and GC metrics.
- Compare repeated runs on the same hardware/configuration. Record limits, workload and instrumentation settings. Use watchdogs and fixed workloads; do not make CI depend on fragile timing thresholds.
- Preserve sanitized summaries. Run these tests without credentials or live inference.

Acceptance: reproducible baseline for future resource-management work, with regressions identified by evidence.

## Delivery and scope

Deliver C1 first, then C2. Small checkpoint fixes necessary for C1 can be included in its commit. Keep C3–C6 independent; do not make the first user-cancellation delivery depend on global concurrency control or shutdown redesign.

Use existing .NET CancellationToken, ActivitySource and Meter. Retain the authorization dispatcher, fresh WASM store per execution, session semantics and provider adapters. No new dependencies or orchestrator unless evidence justifies them.

CatHerder owns the user stop action, turn cancellation source, provider request cancellation, application scopes and external side effects. This library owns guest termination and its bridge contract. A live provider stop-button test belongs in CatHerder integration; the library tests use scripted clients.

## Verification

Run the existing regression suite and add credential-free lifecycle tests. Record results in issue #2 for each completed task. Treat an OperationCanceledException from a cooperative tool as distinct from a completed-but-abandoned operation. No independent security certification is implied.
