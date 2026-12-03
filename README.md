# CatHerder.Agents.CodeMode

Research and design for a Pi-compatible CodeMode extension for Microsoft Agent Framework (MAF) and Microsoft.Extensions.AI.

**Status:** Initial .NET project structure and research documents. No CodeMode implementation exists yet.

## Objective

Let a model generate a small JavaScript or TypeScript program to discover, call and compose authorized tools. Execute the program in an isolated runtime. Return only the selected results to the model.

The primary compatibility target is the model-facing behavior of [Pi Codemode](https://github.com/earendil-works/pi/tree/main/packages/codemode). Use [djs](https://github.com/earendil-works/djs) as the preferred execution engine, subject to a proof of concept. Retain MAF as the agent runtime and the host as the authority for tool invocation.

## Documents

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

## Development

Use the .NET 10 SDK. From the repository root, run:

```sh
dotnet restore
dotnet build --no-restore
dotnet test --no-build
```

The solution contains one library under `src/` and one xUnit test project under `tests/`. The test project contains a single assembly-loading smoke test. NuGet package versions are managed centrally in `Directory.Packages.props`.

The library references Microsoft.Extensions.AI 10.11.1. Keep the initial dependency set small and compatible with the .NET 10 ecosystem. Add MAF-specific and WASM runtime dependencies after the proof of concept determines the integration boundaries. The component names in the architecture document describe possible future separation, not required assemblies.

## License

[MIT](LICENSE). Upstream dependencies retain their own licenses.
