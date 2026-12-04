# Native provider benchmarks

Use the same nine scenarios, tool fixtures, scoring, MAF agent loop and CodeMode runtime as the main [MafBenchmark](../MafBenchmark/README.md). This optional console project adds native provider transports without changing the production library or the existing benchmark. No provider-specific NuGet dependencies are added to the library.

| Provider argument | Transport | Adapter |
|---|---|---|
| anthropic | Anthropic Messages | Anthropic 12.53.0 IChatClient |
| gemini-generate | Gemini generateContent | Google.GenAI 2.2.0 IChatClient |
| gemini-interactions | Gemini Interactions | CatHerder.Agents.AI.Gemini pinned source |
| openai-responses | OpenAI Responses with JSON function tools | Existing MEAI adapter |
| openai-freeform | OpenAI Responses with raw JavaScript custom tool | Benchmark-only HTTP translation |
| openai-chat | OpenAI Chat Completions | Existing MEAI adapter |

## Prepare

```bash
bash scripts/fetch-djs.sh
bash scripts/fetch-gemini-provider.sh
dotnet build samples/MafProviderBenchmark -c Release
```

The source script checks out the Gemini Interactions repository at commit b20fd343444e8203aec5e2df2e91132a947609e9 under ignored artifacts/gemini-provider. It supplies package versions for the upstream source project (MAF 1.28.0, logging 10.0.13). The repository's checked-in preview NuGet package predates current source; the source checkout avoids silently testing the old binary. It does not alter your existing Gemini project. The optional project is not in the default solution; the original build does not require this checkout.

## Run

Set the applicable API key in the environment; do not commit credentials. Specify a model ID that your provider currently accepts. Examples use shell variables so the same Gemini model can be used for both API versions.

```bash
# Native Anthropic Messages
dotnet run --project samples/MafProviderBenchmark -c Release -- \
  anthropic "$CLAUDE_MODEL" all compare --repeat 3

# Native Gemini generateContent and Interactions, same model and API key
dotnet run --project samples/MafProviderBenchmark -c Release -- \
  gemini-generate "$GEMINI_MODEL" all compare --repeat 3
dotnet run --project samples/MafProviderBenchmark -c Release -- \
  gemini-interactions "$GEMINI_MODEL" all compare --repeat 3

# JSON function input versus free-form JavaScript (same OpenAI model)
dotnet run --project samples/MafProviderBenchmark -c Release -- \
  openai-responses "$OPENAI_MODEL" all compare
dotnet run --project samples/MafProviderBenchmark -c Release -- \
  openai-freeform "$OPENAI_MODEL" all compare --verbose
```

Anthropic uses ANTHROPIC_API_KEY; Gemini uses GOOGLE_API_KEY (or GEMINI_API_KEY); OpenAI uses OPENAI_API_KEY. Use the Google AI Studio API-key endpoint, not Vertex/enterprise credentials. OPENAI_BASE_URL is supported for the ordinary OpenAI modes; free-form requires the standard HTTPS OpenAI endpoint. Ensure provider-specific environment overrides are unset when comparing native APIs.

Start with one repetition of orders, discovery, dependencies and session to check tool argument mapping, dynamic discovery and multi-turn state. Then run all nine scenarios, or repeat selected cases. The runner supports compare/off/off-concurrent/only/on, --repeat, --verbose, --max-requests and --out after provider, model, scenario and mode. Reports use the existing benchmark result format and add the provider transport/version metadata. Results are written under artifacts/benchmarks. No credentials or raw HTTP headers are recorded.

## Free-form implementation

The pinned MEAI Responses adapter does not expose custom tool calls as normal AIFunction invocations. The optional benchmark-only HTTP handler changes the codemode declaration to type custom with format text, maps a custom_tool_call's raw input to the existing code argument on the return path, and maps the associated function_call_output back to custom_tool_call_output. All other function tools remain unchanged. The provider sees raw JavaScript, while the MAF invocation and authorization path remains the same. The handler preserves call IDs and supports history replay and previous_response_id. It is non-streaming, text-only, and scoped to a single fresh run. This is an experiment, not a production provider adapter. It uses unconstrained text rather than Pi's optional grammar.

Credential-free checks:

```bash
dotnet run --project samples/MafProviderBenchmark -c Release -- --list
dotnet run --project samples/MafProviderBenchmark -c Release -- --self-test
```

CI builds the provider project and exercises the free-form wire transformation using an in-memory HTTP endpoint. It also exercises the Anthropic, Gemini generateContent, Gemini Interactions and OpenAI Responses adapters through MAF and CodeMode, with scripted HTTP responses and the dependency scenario. No inference is performed. Live benchmarks require real credentials and must be run locally. A successful build or mock test does not establish model support. The model request metric counts IChatClient calls, not necessarily underlying HTTP requests; SDK retries and server continuations can differ. Keep separate transport/model columns in the reports.

Use OffConcurrent as the primary baseline. Compare rotates OffConcurrent, On, Only and Off. Schema v3 reports description sizes and direct/script calls. Use a current Haiku model ID from your Anthropic account, for example `anthropic "$HAIKU_MODEL" search-fetch compare --repeat 3`. The mixed-exposure scenario tests script-only direct-call attempts. The baseline exposes all tools, while On uses mixed exposure and Only hides direct declarations. These modes have equivalent underlying capabilities, not identical visible tool lists.

Both consoles support `--profile baseline|short|combined|compact|discovery|all`. The free-form adapter adjusts the raw-code instruction for both baseline and short formats. See [local validation plan](../../docs/benchmarks/integration-validation.md).
