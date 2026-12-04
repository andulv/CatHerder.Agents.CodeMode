# Architecture and security

Status: proposed design, not an implementation.

## Principles

- Retain MAF as the agent runtime.
- Treat guest scripts as untrusted.
- Use existing host tool authorization and dispatch for every nested call.
- Separate the guest execution engine from the model-facing CodeMode contract.
- Avoid direct filesystem, network, OS or credential access from scripts.
- Keep the library independent of CatHerder application internals.

## Proposed component flow

    MAF agent / chat client
        |
    CodeModeContextProvider
        |
    CodeModeFunction (AIFunction)
        |
    Pi-compatible scripting environment
        |
    djs WASM / Wasmtime .NET
        |
    Host tool dispatcher
        |
    Authorized AIFunctions, MCP tools, application services

The context provider supplies the tool and instructions. The AIFunction executes a script. The scripting environment manages discovery, declarations, state and output. The guest engine runs the program and returns host operation requests. The dispatcher validates and executes each operation under the original caller's identity and permissions.

The dispatcher must not call arbitrary .NET functions or bypass the application's existing authorization pipeline.

## Native .NET option

Embed the djs WASM module with Wasmtime .NET. Port the upstream host adapter at a pinned revision. The host compiles or initializes the engine, configures limits, supplies the script and permitted capabilities, and executes until completion or a host operation is necessary.

On a host operation:

1. Read the guest request and validate its encoding and size.
2. Resolve the capability against the caller's current tool catalogue.
3. Validate arguments and apply policy, approval and quotas.
4. Execute the operation asynchronously through the host dispatcher.
5. Encode the result or error and resume the guest.
6. Repeat until completion, cancellation or a limit violation.

The djs interface is reported to use custom wire encoding and WASM heap access. Validate pointer bounds, lengths, value types, ownership and memory lifetime. Do not assume a simple JSON ABI. Evaluate how multiple outstanding calls, Promise.all and rejection work.

Reuse compiled WASM modules where safe. Use independent guest execution contexts. Measure the cost of initialization, marshalling and tool round trips. Do not share guest state between tenants.

## TypeScript reference or sidecar

The alternative is to reuse upstream Pi Codemode and the djs adapter in a small Node.js service. A bidirectional RPC channel transfers scripts, tool declarations, host calls and results. Use it as a reference implementation or a fallback if the native WASM binding is not ready.

Do not give the sidecar MCP credentials, user credentials or unrestricted data access. The .NET host authorizes all RPC operations. Apply message size, timeout and concurrency limits. Manage process lifecycle and cancellation.

Verify whether the selected standalone Pi package supports the djs adapter directly. QuickJS may still be the default.

## Proposed library boundaries

| Project | Responsibility |
|---|---|
| CatHerder.Agents.CodeMode.Core | Tool catalogue, discovery, declarations, state, execution contract |
| CatHerder.Agents.CodeMode.Djs | WASM host, execution loop, wire encoder, heap reader and snapshots |
| CatHerder.Agents.CodeMode.MicrosoftAI | AIFunction adapter and dispatcher integration |
| CatHerder.Agents.CodeMode.AgentFramework | AIContextProvider, agent integration and exposure |
| Tests | Runtime, compatibility, integration and isolation tests |

These are suggested boundaries, not a requirement to create separate assemblies immediately. Prefer the smallest structure that supports testable separation.

## Security and resource controls

WASM isolation constrains guest memory and capabilities. It does not authorize host operations. Hyperlight offers a distinct hardware isolation boundary; a restricted interpreter alone is not proof of security. Review the actual threat model and dependencies before deployment.

Enforce at least:

- A wall-clock deadline per execution, and memory limits. Fuel, output and host result sizes are not limited.
- Tool-call throttling where a tool needs it, in the host's dispatcher (the sandbox does not limit the number of host calls).
- Cancellation of guest execution and cancellation propagation to host calls.
- Per-call argument validation, authorization and approval.
- Tenant/session isolation for stores, execution handles and snapshots.
- Auditing of nested calls, timings, errors, limits and identity.
- Redaction of secrets in traces and model output.
- Explicit handling of partial failures and external side effects.

Do not rely on ordinary MAF middleware to enforce these policies for nested calls. The host dispatcher must enforce them explicitly. Treat tool output as untrusted data rather than new authority.

## Durable execution (later)

djs snapshots may permit suspension during a long tool call or user approval, release of VM memory and restoration after process restart. Investigate serialization, ABI compatibility, snapshot size and the treatment of pending promises.

The host must persist execution identity, authorized scope, pending operation IDs and completed results separately. Revalidate authorization on resume. Use idempotency or reconciliation for external side effects. A VM snapshot cannot guarantee exactly-once execution of a remote operation.

Do not implement durability before the MVP unless the runtime proof of concept requires it.

References: [djs host interface](https://github.com/earendil-works/djs/blob/main/docs/host.md), [djs wrapper](https://github.com/earendil-works/djs/blob/main/js/src/sandbox.ts), [Wasmtime .NET](https://github.com/bytecodealliance/wasmtime-dotnet), [MAF CodeAct](https://learn.microsoft.com/en-us/agent-framework/agents/code-act?pivots=programming-language-csharp).
