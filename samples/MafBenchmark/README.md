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

Modes: off (all original functions, serial invocation), off-concurrent (all original functions with MAF parallel invocation enabled), only (codemode only), on (direct tools plus codemode according to exposure), and compare (OffConcurrent, On, Only and Off). Every mode receives the same underlying tools. The discovery scenario exposes all 100 tools directly in both Off variants and defers all 100 in Only. No separate direct-tool discovery middleware is used; this is a comparison of a normal MAF full catalogue with CodeMode discovery, not an isolated sandbox speed comparison.

The pinned MAF version supports `ChatClientAgentOptions.AllowConcurrentInvocation`. Off-concurrent verifies that independent calls overlap by checking the fixture ledger's peak concurrency. This does not alter the model-generated batch size or the existing serial Off baseline.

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
| small | 2 | Single necessary stock lookup; irrelevant price tool |
| search-fetch | 3 | Select an approved document from search results, then fetch it; mixed direct, script-only and deferred exposures |

Every run uses a new fixture, agent session and (when enabled) CodeModeSession. Each turn has an exact expected JSON answer. The existing strict scorer accepts object key order differences, equivalent decimal numeric values and a single JSON fence. Array order matters. It checks required tool calls, including arguments encoded as coverage keys, and rejects decoy calls. Schema v2 retains that strict result while reporting semantic-answer correctness and operational tool-policy correctness independently. Semantic scoring accepts one unambiguous JSON answer surrounded by prose/fences, but rejects incorrect, missing, or multiple conflicting JSON values. Operational scoring still requires all tool coverage and rejects decoys and prohibited retries. These are task-specific checks, not a general assessment of reasoning.

The parallel scenario configures a 32-call concurrency limit for the benchmark, above the library default. Local asynchronous operations wait 50 ms to make concurrency observable. No external tools or filesystem mutation are involved.

## Results

The runner prints strict pass/fail, wall time, model request count, local call count, peak simultaneous asynchronous calls, provider-reported input/output tokens and model-visible tool-result characters. The last metric counts characters in results passed to the chat adapter, including repeated history, not wire bytes or tokens. Reports contain per-turn strict, format and semantic scores, aggregate operational scoring, coverage, a sanitized request trace, generated scripts and bounded tool-result previews. Missing token usage is recorded as null.

Each completed run is saved to the report file, normally under ignored artifacts/benchmarks. The report schema is version 3. It adds CodeMode description characters, estimated tokens (ceiling of characters / 4), total function declaration characters (name, description, input schema; not wire size), direct/script model call counts, and unavailable direct-call attempts. Such attempts fail aggregate operational scoring. On enables concurrent direct invocation, matching the OffConcurrent baseline. Use OffConcurrent as the main comparison; Off is a historical serial reference. The default limit is 20 model requests and three minutes per run. Set --max-requests to adjust the request limit. Repeat up to ten times; compare rotates all four modes to reduce cache/order bias. API calls can incur costs. Ctrl-C cancels the active run. Exit code 1 indicates an incorrect or failed strict/operational run.

Do not infer a speed advantage from one run. Compare correctness first, then the request counts, token usage and times for successful pairs of runs. Providers can cache prompts or use server-side conversation state. Timing excludes process startup, WASM compilation and fixture creation.

## Credential-free checks

```bash
dotnet run --project samples/MafBenchmark -- --self-test
dotnet test
```

The self-test executes each known-correct reference script through the actual CodeMode AIFunction and scores the result. Reference scripts and expected answers are not supplied to the live model. The xUnit tests exercise the same fixtures and scorer. CI requires no API credentials.

The test project uses the standard VSTest/xUnit runner so it integrates with a parent solution's normal `dotnet test` command. The live-provider results must be obtained separately; fixture tests do not establish live model success.

## Prompt and discovery experiments (#4 and #6)

Use `--profile` with either benchmark console. Default baseline retains the current description and discovery format. Profiles:

| Profile | Difference |
|---|---|
| baseline | Current format |
| short | Short fixed instructions only |
| combined | Group inline tool declarations by namespace |
| compact | Short + combined |
| discovery | Short discovery entries; full describeTool unchanged |
| all | All three experiments |

No provider credentials are necessary to measure declaration and discovery sizes:

```bash
dotnet run --project samples/MafBenchmark -c Release -- --inspect
```

This prints CSV-like tables for every scenario, profile and mode, then actual serialized discovery result lengths for the 100-tool fixture. Counts are characters and approximate tokens, not provider billing. NestedDispatches records actual calls entering the script dispatcher; DirectModelCalls and ScriptModelCalls count requested model calls, not necessarily successful invocations.

For live testing, start with a baseline before enabling one experiment at a time. Use a separate report file per model, mode, scenario and profile. The default compare now runs four modes, so avoid repeating identical direct baselines for each profile; compare only On or Only when isolating prompt changes. See [local validation plan](../../docs/benchmarks/integration-validation.md).
