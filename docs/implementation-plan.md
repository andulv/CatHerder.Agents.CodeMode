# Implementation plan

Status: proposed. No implementation or runtime tests have been completed.

## Phase 0 — Verify dependencies and compatibility target

- Pin upstream Pi and djs commits. Record supported licenses and redistribution obligations.
- Inspect the standalone Codemode library and djs Pi VM adapter.
- Record the exact model-facing tool description, schema, scripting globals and exposure behavior.
- Select supported .NET, MAF, Microsoft.Extensions.AI and Wasmtime versions.
- Establish a minimal reference runner from upstream Pi. Use the upstream engine and fixtures where possible.

Exit criterion: a reproducible upstream reference and a documented list of supported features and intentional exclusions.

## Phase 1 — Native djs proof of concept

- Load the djs WASM module using Wasmtime .NET.
- Run a trivial script and read its result.
- Implement value encoding and decoding for strings, numbers, booleans, null, arrays and objects.
- Execute one asynchronous host call and resume the guest.
- Execute multiple calls concurrently. Test Promise.all and rejected promises.
- Test fuel exhaustion, memory limits, cancellation and malformed input.
- Compare behavior and overhead with the upstream runner.

Exit criterion: C# can run and interrupt an isolated script, service host requests and return results without a Node.js process. If this fails, document the blocker and evaluate QuickJS-WASI or a TypeScript sidecar.

## Phase 2 — Core CodeMode

- Implement the script-level tool registry and discovery functions.
- Generate declarations from registered tool schemas.
- Match upstream output formatting, errors and session store semantics.
- Implement per-tool exposure and limits.
- Route each call through a supplied host dispatcher.
- Add compatibility tests using the same tools and scripts in Pi and .NET.

Exit criterion: representative scripts execute unchanged and produce equivalent results for the supported contract.

## Phase 3 — MAF integration

- Implement an AIFunction named codemode with a JSON code argument as a fallback.
- Add an AIContextProvider for instructions and exposure.
- Support direct and scripted access to authorized tools as configured.
- Adapt existing Microsoft.Extensions.AI and MCP tools.
- Verify provider-specific transport, structured output and image handling.
- Integrate with the host session lifecycle.

Exit criterion: an unmodified MAF agent discovers and composes tools through CodeMode. Nested calls use the original host authorization context.

## Phase 4 — Production hardening

- Test cross-tenant access denial and hidden tool discovery.
- Test timeouts, cancellation, resource exhaustion and concurrency.
- Test invalid schemas, invalid arguments and guest/host encoding failures.
- Test state isolation, rollback and oversized results.
- Test approval enforcement for nested side-effecting operations.
- Test dependency updates against pinned compatibility fixtures.
- Benchmark representative workflows versus direct tool calling and upstream Pi.

Record latency, inference turns, input/output tokens, memory, initialization and host-call overhead. Include external latency separately.

Exit criterion: documented security limits, no known critical isolation failures in the defined threat model, reproducible compatibility and performance tests.

## Phase 5 — Optional durable execution

Investigate suspend/resume, approval waits, snapshots, service restart recovery and deterministic replay. Define a persistence protocol for pending external operations and authorization changes. Treat this as a separate deliverable.

## Acceptance criteria

- The model sees the same scripting interface as Pi for the supported subset.
- Equivalent tool catalogues and scripts yield equivalent results.
- The application remains the authority for discovery and invocation.
- Intermediate results do not enter the model context unless selected for output.
- Untrusted scripts cannot obtain capabilities outside the permitted host catalogue.
- Failures and limit violations are observable and do not corrupt other sessions.
- No MAF fork is required.

## Initial effort estimates

These are rough session estimates for an experienced developer with coding-agent assistance, not commitments or measured results.

| Work | Estimate |
|---|---|
| TypeScript reference runner | 1–2 days |
| MAF integration | 0.5–1 day |
| Discovery and exposure | 1–2 days |
| Native djs WASM binding | 3–6 days |
| Session store and output | 1–2 days |
| Compatibility tests | 2–3 days |
| Limits and security hardening | 2–4 days |
| Optional durability | 3–5 days |

A native implementation might take 2–4 weeks, excluding extensive security testing and durable execution. Re-estimate after Phase 1.

## Open decisions

- Exact Pi and djs versions and compatibility subset.
- Stability and maintenance cost of the djs WASM ABI.
- Native .NET first versus reference sidecar first.
- Tool search algorithm, naming and namespace rules.
- Provider-specific free-form tool transport.
- Session state integration and branch behavior.
- Isolation boundary for public multi-tenant deployments.
- Which specialized model services, if any, to expose.
- Whether to publish independent NuGet packages.

Do not treat the proposed project structure or estimates as fixed requirements. The user requested documentation only at this stage.
