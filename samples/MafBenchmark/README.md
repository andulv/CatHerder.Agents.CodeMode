# MAF CodeMode benchmarks

This console application evaluates live-model behaviour with deterministic synthetic tools. It does not replace the weather sample. All scenarios run through an ordinary MAF ChatClientAgent.

## Run

From the repository root:

```bash
bash scripts/fetch-djs.sh
export OPENAI_API_KEY="your-api-key"
export OPENAI_CHAT_MODEL_NAME="gpt-6-luna"
dotnet run --project samples/MafBenchmark -c Release -- all compare --repeat 3
```

Use OPENAI_BASE_URL for an OpenAI-compatible service, such as Fireworks. Set the corresponding API key and model name. The standard OpenAI endpoint uses Responses; other endpoints use Chat Completions.

```bash
dotnet run --project samples/MafBenchmark -- --list
dotnet run --project samples/MafBenchmark -- orders compare --verbose
dotnet run --project samples/MafBenchmark -- discovery only --repeat 3
dotnet run --project samples/MafBenchmark -- all compare --out artifacts/benchmarks/run.json
```

Modes: off (all original functions), only (codemode only), on (direct tools plus codemode according to exposure), compare (off and only). Off and only receive the same underlying tools. The discovery scenario exposes all 100 tools directly in Off and defers all 100 in Only. No separate direct-tool discovery middleware is used; this is a comparison of a normal MAF full catalogue with CodeMode discovery, not an isolated sandbox speed comparison.

## Scenarios

| Name | Tools | Task |
|---|---:|---|
| orders | 2 | Nested object and array arguments, filters, date range, paging, sorting, dependent shipping quotes |
| discovery | 100 | Find three relevant tools among 97 decoys, then chain three calls |
| large-results | 1 | Filter and aggregate 160 records with irrelevant text |
| dependencies | 4 | Resolve project, branch, revision and read a file |
| parallel | 2 | List 24 sensors and read every sensor |
| failures | 2 | Read six nodes, two of which fail; recover and aggregate |
| session | 1 | Retain a read-once calibration record across two turns |

Every run uses a new fixture, agent session and (when enabled) CodeModeSession. Each turn has an exact expected JSON answer. The scorer accepts object key order differences, equivalent decimal numeric values and a single JSON fence. Array order matters. It checks required tool calls, including arguments encoded as coverage keys, and rejects decoy calls. These are task-specific correctness checks, not a general assessment of reasoning.

The parallel scenario configures a 32-call concurrency limit for the benchmark, above the library default. Local asynchronous operations wait 50 ms to make concurrency observable. No external tools or filesystem mutation are involved.

## Results

The runner prints pass/fail, wall time, model request count, local call count, peak simultaneous asynchronous calls, provider-reported input/output tokens and model-visible tool-result characters. The last metric counts characters in results passed to the chat adapter, including repeated history, not wire bytes or tokens. Missing token usage is recorded as null. The JSON report contains each answer, scoring details, missing calls and tool coverage.

Each completed run is saved to the report file, normally under ignored artifacts/benchmarks. The default limit is 20 model requests and three minutes per run. Set --max-requests to adjust the request limit. Repeat up to ten times; compare alternates the mode order each repetition to reduce cache/order bias. API calls can incur costs. Ctrl-C cancels the active run. Exit code 1 indicates an incorrect or failed run.

Do not infer a speed advantage from one run. Compare correctness first, then the request counts, token usage and times for successful pairs of runs. Providers can cache prompts or use server-side conversation state. Timing excludes process startup, WASM compilation and fixture creation.

## Credential-free checks

```bash
dotnet run --project samples/MafBenchmark -- --self-test
dotnet test
```

The self-test executes each known-correct reference script through the actual CodeMode AIFunction and scores the result. Reference scripts and expected answers are not supplied to the live model. The xUnit tests exercise the same fixtures and scorer. CI requires no API credentials.

If the local .NET/MTP configuration prevents dotnet test, run the xUnit test project directly after building:

```bash
dotnet run --project tests/CatHerder.Agents.CodeMode.Tests -c Release
```

The live-provider results must be obtained separately; fixture tests do not establish live model success.
