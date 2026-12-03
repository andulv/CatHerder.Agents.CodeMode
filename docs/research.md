# Research and alternatives

Date: 2026-12-03. Status: research notes, not tested results.

## Problem

Ordinary tool calling requires the model to process intermediate tool results and decide on subsequent calls. CodeMode gives the model a programmatic interface to the same tools. The script can branch, loop, execute calls concurrently, filter large results and return only relevant data.

This reduces inference round trips and context consumption. It does not eliminate inference, external tool latency or the need to validate tool calls.

## MAF CodeAct and Pi Codemode

| Property | MAF CodeAct | Pi Codemode |
|---|---|---|
| Model-facing tool | execute_code | codemode |
| Guest language | Python or JavaScript (backend dependent) | JavaScript |
| Execution | Hyperlight or local Python | QuickJS/WASM in the documented implementation; djs integration under development |
| Tool discovery | Registered tools; no equivalent discovery API identified in session research | ALL_TOOLS, searchTools, describeTool, describeNamespace |
| Concurrency | Backend dependent | Promise-based |
| State | Host-managed | Session store with transactional updates |
| Isolation | Hyperlight micro-VM or local subprocess | Restricted guest interpreter |
| Integration | AIFunction and AIContextProvider | Standalone TypeScript library and Pi integration |

Sources:
- [MAF CodeAct documentation](https://learn.microsoft.com/en-us/agent-framework/agents/code-act?pivots=programming-language-csharp)
- [MAF Hyperlight NuGet package](https://www.nuget.org/packages/Microsoft.Agents.AI.Hyperlight)
- [Hyperlight sandbox API package](https://www.nuget.org/packages/Hyperlight.HyperlightSandbox.Api)
- [Pi Codemode documentation](https://docs.pi.dev/latest/codemode)
- [Pi Codemode source](https://github.com/earendil-works/pi/tree/main/packages/codemode)

The research found published Hyperlight packages despite a missing-dependency warning in the MAF documentation. Package restoration and execution were not tested. Review the selected MAF version for changes to the middleware pipeline. In particular, nested CodeAct tool calls may bypass per-function middleware and approval. Do not assume that ordinary agent middleware protects nested calls.

## Candidate runtimes and frameworks

| Candidate | Relevance |
|---|---|
| [djs](https://github.com/earendil-works/djs) | Preferred guest engine. Rust implementation, WASM, fuel, host-driven execution, snapshots. Designed for agent scripts and Pi integration. |
| [QuickJS-WASI](https://github.com/vercel-labs/quickjs-wasi) | Alternative WASM guest engine; snapshot/restore and host callbacks. |
| [Psychoscript](https://github.com/anomalyco/psychoscript) | OpenCode-related interpreter; restricted JavaScript and serializable execution. |
| [Vercel Run SDK](https://github.com/vercel-labs/run) | Standalone QuickJS execution library, asynchronous host functions and limits. Potential sidecar. |
| [Executor](https://github.com/UsefulSoftwareCo/executor) | Higher-level tool orchestration; discovery, MCP/OpenAPI and approval. |
| [ISO4 Sandbox](https://www.npmjs.com/package/@iso4/sandbox) | V8-based execution with process isolation. |
| [Cloudflare Codemode](https://github.com/cloudflare/agents) | Agent-focused code execution and tool composition. |
| [TanStack AI](https://tanstack.com/ai) | CodeMode integration candidate. |
| [LangChain Deep Agents](https://github.com/langchain-ai/deepagents) | Python-side agent execution candidate. |
| [Jint](https://www.nuget.org/packages/Jint/) | Pure C# JavaScript interpreter. Evaluate additional isolation for untrusted guests. |
| [ClearScript](https://github.com/microsoft/ClearScript) | V8 and .NET integration; evaluate isolation and limits. |
| [Cocoar.JsEval](https://www.nuget.org/packages/Cocoar.JsEval.Engine) | Higher-level Jint wrapper. |
| [Xript.Runtime](https://www.nuget.org/packages/Xript.Runtime) | Jint-based runtime. |
| [Hyperlight](https://github.com/hyperlight-dev/hyperlight-sandbox) | Hardware isolation; additional virtualization requirements. |
| [Wasmtime .NET](https://github.com/bytecodealliance/wasmtime-dotnet) | Candidate WASM host for djs and QuickJS-WASI. |

Other leads from the session: HyperAgent, Denosaurs and Pydeno. These were not examined in sufficient depth to recommend them. Verify current projects, licenses, versions, links and claims before selecting a dependency.

## djs

Read these upstream resources first:

- [Project](https://github.com/earendil-works/djs)
- [Host integration](https://github.com/earendil-works/djs/blob/main/docs/host.md)
- [Pi integration guide](https://earendil-works.github.io/djs/pi.html)
- [Pi adapter](https://github.com/earendil-works/djs/blob/main/js/pi/vm.ts)
- [JavaScript host wrapper](https://github.com/earendil-works/djs/blob/main/js/src/sandbox.ts)
- [Tests](https://github.com/earendil-works/djs/tree/main/tests)
- [Benchmarks](https://earendil-works.github.io/djs/benchmarks.html)

Session research indicates that djs has a zero-import WASM module, a host-driven execution protocol and a custom wire/heap interface. These properties make a C# host feasible without a Node.js dependency. Verify the ABI and value encoding at the selected commit. Do not assume the ABI is stable.

The reported upstream benchmark (28 November 2026) gives approximately 0.08 ms VM initialization for djs, compared with 0.24 ms for QuickJS-WASI. The reported aggregate script execution times relative to djs are QuickJS 1.41x, QuickJS-NG 1.44x, QuickJS-WASI 1.62x and Psychoscript 1.64x. These are developer benchmarks, not independent tests. They exclude external service latency and do not measure C# interop costs.

## Recommendation

Prefer a native .NET djs host through Wasmtime if a proof of concept establishes compatibility and acceptable interop cost. Use upstream Pi as the behavioral reference, not as a replacement agent runtime. A TypeScript sidecar can provide a baseline with less porting work. Keep QuickJS-WASI and Jint as fallback candidates.

Durable execution is promising but not necessary for the MVP. A snapshot does not by itself make external operations transactional or exactly once.
