# Cancel an agent turn

Pass the application's turn cancellation token to MAF. For example:

```csharp
await agent.RunAsync(prompt, session, cancellationToken: turnToken);
```

For streaming, pass the same token to RunStreamingAsync and cancel the turn when the user presses Stop. The application owns the CancellationTokenSource. Do not cancel a shared runtime or unrelated agent sessions to stop one turn.

CodeMode propagates the token through the AIFunction, session gate, guest interrupt and nested dispatcher. Pass the nested token into asynchronous tools and network requests. An observed caller cancellation throws OperationCanceledException; it is not a script result for the model. MAF and the provider must also honor cancellation. A tool already admitted at the cancellation boundary may still run with a cancelled token.

## Session commit

A successful script stages changes. CodeModeSession checks cancellation under its gate immediately before applying all staged writes. This check is the commit point: if cancellation was observed before it, the changes are discarded. Once the check passes, all writes are applied without interruption. Later cancellation does not reverse a completed commit, even if the enclosing agent turn reports cancellation. A host that manages CodeModeStoreWrites must implement the same policy for its own commit.

## Limits

Cancellation requests are cooperative for host code. A guest can terminate while an asynchronous host tool remains active. Do not dispose application scopes or claim external effects are undone simply because the agent turn stopped. Synchronously blocking tools/cancellation callbacks and runtime shutdown require separate lifecycle work. See [the plan](plans/cancellation-execution-lifecycle.md) and [diagnostics](diagnostics.md).

## Termination outcomes

Caller cancellation propagates to the caller. A script deadline returns a timeout error from the sandbox; it is the only bound on a script's CPU work. Explicit exit and normal return can succeed while unused host calls are still active; unfinished calls receive cancellation. Tool-local cancellation becomes a recoverable host error unless the enclosing execution is cancelled.

Cancellation callback exceptions are contained at the bridge cancellation boundary and counted in `codemode.runtime.cancellation.callback_failures`. They do not replace the guest outcome or escape a deadline timer. Cancellation callbacks must still return promptly; this does not isolate blocking callbacks or arbitrary synchronous host code.

At djs IDLE, the runtime checks the root promise through ABI 18 vm_outcome before waiting for open host calls. A settled entry promise terminates the guest even if it has unused pending operations. This follows the pinned upstream djs host protocol.
