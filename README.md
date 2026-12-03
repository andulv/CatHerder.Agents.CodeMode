# CatHerder.Agents.CodeMode

Research and design for a Pi-compatible CodeMode extension for Microsoft Agent Framework (MAF) and Microsoft.Extensions.AI.

**Status:** Initial working native djs/Wasmtime implementation and Microsoft.Extensions.AI integration. Development and integration experiments only.

## Objective

Let a model generate a small JavaScript or TypeScript program to discover, call and compose authorized tools. Execute the program in an isolated runtime. Return only the selected results to the model.

The primary compatibility target is the model-facing behavior of [Pi Codemode](https://github.com/earendil-works/pi/tree/main/packages/codemode). Use [djs](https://github.com/earendil-works/djs) as the preferred execution engine, subject to a proof of concept. Retain MAF as the agent runtime and the host as the authority for tool invocation.

## Documents

- [Pi compatibility status](docs/pi-compatibility-status.md): Implemented compatibility changes, reference revision, and known differences.

- [Usage and integration](docs/usage.md): Build, register CodeMode with MAF, configure tools and session state.

- [Research and alternatives](docs/research.md): MAF CodeAct, Pi Codemode, djs and alternative runtimes.
- [Model-facing compatibility](docs/compatibility.md): Proposed API, prompt and transport compatibility.
- [Architecture and security](docs/architecture.md): Native .NET design, sidecar alternative and isolation boundaries.
- [Implementation plan](docs/implementation-plan.md): Experiments, priorities, acceptance criteria and open questions.

## Scope

- Expose existing MAF/Microsoft.Extensions.AI and MCP tools through CodeMode.
- Match upstream Pi scripting behavior as closely as possible.
- Support asynchronous tool calls, dynamic discovery, structured output and session-scoped data.
- Keep authorization, auditing and execution limits in the host.
- Evaluate durable script suspension and resumption after the initial implementation.

Do not replace the agent runtime or implement a new JavaScript dialect. Do not give scripts unrestricted access to the host filesystem, network or credentials.

The documents record research and proposals from 3 December 2026. They are not a validated specification. Verify upstream versions, interfaces, licenses and security properties before implementation.

## Benchmark console

See [MAF CodeMode benchmarks](samples/MafBenchmark/README.md) for seven deterministic scenarios, live-model comparisons, correctness scoring and JSON reports.

## Console sample

See [MAF console sample](samples/MafConsole/README.md) for a live-model comparison of ordinary MAF function calls and CodeMode using the same local tools.

## Development

Use the .NET 10 SDK. From the repository root, run:

```sh
bash scripts/fetch-djs.sh
dotnet restore
dotnet build --no-restore
dotnet test --no-build
```

The solution contains one library under `src/` and one xUnit test project under `tests/`, and a console application under `samples/`. The test project contains runtime, scripting API, authorization-boundary and Microsoft.Extensions.AI/MAF integration tests, in addition to the initial proof of concept. NuGet package versions are managed centrally in `Directory.Packages.props`.

The library references Microsoft.Extensions.AI 10.11.1 and Wasmtime 48.0.2. MAF is a test and sample dependency. The production library uses the AIFunction contract. The component names in the architecture document describe possible future separation, not required assemblies.

## djs proof of concept

See [djs/Wasmtime proof of concept](docs/djs-proof-of-concept.md) for the pinned runtime artifact, tests, and decision gate. See the usage document for the initial implementation and limitations.

## License

[MIT](LICENSE). Upstream dependencies retain their own licenses.
