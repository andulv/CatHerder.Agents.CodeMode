# Issue #1 benchmark follow-up — status and implementation comment

Date: 3 December 2026

Repository state: benchmark follow-up implemented after upstream `420d4c6`; current HEAD also contains the initial Responses-API and benchmark-summary commit.

Reference target: Pi `9f9eb42d977966e375cc42ec8cf432b32012dab3`

Installed comparison runtime: Pi `1.6.1`, `@earendil-works/pi-codemode 1.6.1`, QuickJS

.NET: 10.0.404; Microsoft.Agents.AI / Microsoft.Extensions.AI 1.28.0 / 10.11.1; djs 0.3.1, Wasmtime 48.0.2

## Status

- [x] Retain strict scoring and add independent format, semantic and operational scoring.
- [x] Add deterministic scorer tests for prose/fences, incorrect values, ambiguity and missing/prohibited calls.
- [x] Version the MAF report schema from 1 to 2.
- [x] Record sanitized generated scripts, direct/model tool calls, bounded model-visible results and per-request accumulated result characters.
- [x] Add a verified `OffConcurrent` MAF baseline using the pinned framework's `AllowConcurrentInvocation` setting.
- [x] Add a Pi 1.6.1 comparison adapter and reproduction guide.
- [x] Diagnose the original Qwen discovery report with five traced repetitions.
- [x] Re-run inconsistent MAF cases rather than relying on one sample.
- [x] Compare Qwen, GLM and DeepSeek cases in Pi; run GPT-6 Luna in Pi through standard OpenAI Responses as a control.
- [x] Run the live multimodal smoke in MAF and Pi with actual image content.
- [x] Preserve synthetic sanitized summaries and representative traces in Git.
- [x] Existing tests, fixture self-tests and build pass without provider credentials.
- [ ] Run every Pi model × every scenario × three repetitions. Bounded by model/provider cost and, for the local server, runtime. The prioritized matrix below was completed; the exact skips are documented.

## Implementation changes

### Scoring and traces

`MafBenchmark` now reports:

- **Strict answer correctness**: the original whole-value rule; a single JSON value/fence and exact semantic JSON equality.
- **Semantic correctness**: one unambiguous JSON value matching the expected result, with prose or a fence allowed.
- **Operational correctness**: all required tool coverage, zero decoy/prohibited calls and zero prohibited retries.
- **Overall correctness**: strict answer correctness plus operational correctness, preserving the old pass/fail meaning.

The semantic extractor does not choose a matching substring from conflicting candidates. It rejects zero candidates, an incorrect value and multiple distinct JSON candidates.

Schema v2 adds separate per-turn fields and sanitized request traces. Each trace records generated `codemode` JavaScript, direct/model function arguments, tool result length and a bounded synthetic preview. The 16,000-character preview bound is reflected in the report; the exact `Length` and accumulated `ModelVisibleResultChars` remain available. Tool data in these benchmarks is synthetic.

### Concurrent direct MAF baseline

Pinned MAF supports `ChatClientAgentOptions.AllowConcurrentInvocation`; the default remains false. The benchmark now exposes:

- `Off`: original serial MAF function invocation.
- `OffConcurrent`: the same tools, fixture, prompt and agent loop, with MAF concurrent invocation enabled.
- `Only`: CodeMode.

A credential-free test emits 24 model-requested direct function calls and verifies the fixture's peak concurrency is 1 in `Off` and greater than 1 in `OffConcurrent`. Live runs below check overlap in the same ledger.

### Pi adapter

The reproducible adapter is under `samples/PiBenchmark/`:

- Pi 1.6.1 extension registering equivalent synthetic tools and schemas.
- RPC runner using fresh ephemeral sessions, with the two `session` turns sharing one Pi process.
- Separate Off/Only selection and codemode-only configuration.
- Sanitized request/script/tool/usage traces.
- No provider credentials persisted in the repository.

Important approximation: Pi uses its own QuickJS backend, prompt assembly, provider adapters and raw JavaScript transport. Pi 1.6.1 is newer and not assumed byte-equivalent to the pinned reference commit. MAF reports are therefore compared with Pi's own behavior, not treated as a direct backend identity test.

## Qwen discovery diagnosis

### MAF / djs, `qwen3.8-flash-next-iq3_s`

Five fresh CodeMode-only `discovery` runs all completed the three required calls and all five passed strict + semantic + operational scoring. The inefficient behavior was not caused by a failed script or a missing declaration.

Observed request counts and accumulated model-visible tool-result characters:

| Repetition | Requests | Accumulated result chars | Largest unique newly produced result |
|---:|---:|---:|---:|
| 1 | 6 | 100,546 | 23,398 |
| 2 | 3 | 2,646 | 763 |
| 3 | 4 | 70,427 | 23,398 |
| 4 | 3 | 10,538 | 4,698 |
| 5 | 3 | 11,334 | 5,059 |

The 6-request/100,546-character run printed a poor discovery script sequence:

1. One script tried `describeTool ? Object.keys(ALL_TOOLS).slice(0,50) : []`, plus a second search for `incident`.
2. The next model turn searched for `SLA` and returned `ALL_TOOLS.slice(0, 100)`.
3. The 100-entry `ALL_TOOLS` result was 23,398 characters.
4. It then called the three relevant tools in three separate scripts.
5. Prior tool results remained in MAF history and were re-sent, so the 23,398-character catalogue was accumulated repeatedly.

`100,546` is accumulated history, not 100,546 newly unique characters. The same run's distinct newly produced CodeMode results totaled about 24,969 characters. A 23,398-character `ALL_TOOLS` result was responsible for roughly 94% of that unique payload.

Other repetitions show the same model sometimes selected a compact strategy: two `searchTools()` calls, then one script chaining all three tool calls. Multi-word searches can still request `limit: 20`; because the query matches descriptions such as “reference number,” this may return 20 entries and 4,698–5,059 characters. This is bounded by the model-chosen limit, not truncation, and there were no djs script errors.

**Conclusion:** the original 54,697-character result is explained by Qwen choosing a broad `ALL_TOOLS`/high-limit discovery script and repeated conversation history. The newer trace reproduced this behavior at 100,546. It is model strategy plus normal accumulated history. There is no evidence that the CodeMode runtime printed `ALL_TOOLS`, repeated searches, or truncated incorrectly on its own.

The complete sanitized trace is in [`data/2026-12-03-issue-1/maf-qwen-discovery-trace.json`](data/2026-12-03-issue-1/maf-qwen-discovery-trace.json).

### Pi / QuickJS comparison

Five Pi discovery Off runs passed semantics and operational coverage 5/5, but only 3/5 were strict because Qwen added prose around the correct JSON. Five Pi CodeMode-only runs passed strict + operational scoring 2/5. In the other three, Qwen emitted literal XML-like `<tool_call>...` text rather than a provider tool call, so Pi did not execute any synthetic tool. This differs from MAF, where the provider adapter decoded actual function calls on all five runs.

The Pi trace therefore does **not** support attributing Qwen's MAF ALL_TOOLS payload to a djs-specific discovery API defect. It does show a separate model/transport compatibility failure: Qwen sometimes emits pseudo tool-call syntax with the Pi/OpenAI-compatible harness. Representative passing and failing Pi traces are in [`data/2026-12-03-issue-1/pi-qwen-discovery-traces.json`](data/2026-12-03-issue-1/pi-qwen-discovery-traces.json).

## Correctness diagnosis

### Formatting failures

- **GLM `orders` in MAF:** 3/3 semantic and operational, 2/3 strict. The failing run generated correct search and shipping JavaScript, executed all four required calls and returned `O-101/70`, but prefixed prose. Pi GLM passed this scenario strictly in the single full-matrix run.
- **GLM `parallel` in MAF:** all three runs executed all 25 calls and passed operational coverage. Two Only runs passed strict; one CodeMode run produced the wrong `maxValue` (`140`) despite a script that returned all 24 actual readings. That is a model aggregation error, not a host-call or tool-argument error. In Pi, GLM's `orders` and `parallel` CodeMode runs passed strictly.
- **DeepSeek `failures` in MAF:** across three repetitions of all three modes, all 9 runs were semantic + operational, but all six direct variants failed strict because the model added prose/fences. CodeMode passed strictly 2/3. Pi DeepSeek passed direct 3/3 and CodeMode 2/3; the lone Pi CodeMode failure retried a failed tool, an operational error.
- **Qwen `failures`:** MAF repeat 3 passed 3/3 in Off, OffConcurrent and Only. The initial single-run failure was not stable. Pi Qwen also passed both modes in the corrected full comparison.
- **Qwen `session`:** MAF Off passed 2/3; one run violated the first-turn response shape by revealing details and extra fields while still correctly retaining values. OffConcurrent passed 3/3 and Only passed 3/3. Pi passed both modes in the corrected full comparison. The old failure was model instruction-following variability; no CodeMode store loss was reproduced.

This evidence does not justify changing runtime or production script behavior to optimize for one model's malformed output.

## Concurrent baseline results

All values below are medians for strict-successful runs, except GLM parallel's failed strict variants, where no latency is interpreted as a gain.

### GPT-6 Luna, `parallel`, three repetitions

| Mode | Strict + operational | Requests/run | Peak overlap | Median | Range |
|---|---:|---:|---:|---:|---:|
| Off | 3/3 | 3 | 1 | 7.99 s | 7.95–10.34 s |
| OffConcurrent | 3/3 | 3 | 24 | 6.74 s | 6.62–7.01 s |
| Only | 3/3 | 2 | 24 | 3.56 s | 3.55–4.90 s |

Host concurrency removed about 1.25 s of median I/O time without changing request count. CodeMode removed one inference round trip and reduced model-visible tool-result characters from 226 to 104, accounting for the remaining larger improvement. This is the clearest separation of host concurrency from inference orchestration.

### Local Qwen, `parallel`, three repetitions

| Mode | Strict + operational | Requests/run | Peak overlap | Median | Range |
|---|---:|---:|---:|---:|---:|
| Off | 3/3 | 3 | 1 | 14.14 s | 14.13–18.16 s |
| OffConcurrent | 3/3 | 3 | 24 | 13.09 s | 13.02–13.21 s |
| Only | 3/3 | 4–5 | 24 | 12.59 s | 11.57–17.69 s |

The direct framework concurrency worked. CodeMode did not reduce model requests for Qwen in this scenario; it varied from four to five requests and produced much more accumulated tool-result history, so latency should be interpreted cautiously.

### GLM, `parallel`, three repetitions

- Off: 3/3 semantic + operational, 2/3 strict; peak 1.
- OffConcurrent: 3/3 semantic + operational, 0/3 strict due prose; peak 20. The provider emitted at most 20 independent calls in one batch in these samples.
- Only: 3/3 operational, 2/3 semantic and strict; peak 24. The third run had correct tool coverage but a wrong `maxValue`.

No failed-run latency is claimed as a performance gain.

## MAF vs Pi comparison

### Pi GPT-6 Luna control

Standard OpenAI Pi provider, Responses API, `gpt-6-luna`, one run per scenario:

- Off: 7/7 strict.
- Only: 6/7 strict; `large-results` returned count 5 with the correct six IDs and total, after a CodeMode script returned the entire dataset instead of aggregating it.

A three-repeat Only rerun of `large-results` passed 2/3 and failed 1/3 the same way. MAF GPT-6 Luna passed this scenario and all others in the baseline. This is generated-script/model variability: the Pi run performed the required tool call, but it chose to expose the full result rather than calculate inside JavaScript, then miscounted. No djs runtime failure was involved.

The `openai-codex` provider could not be used because its usage limit was reached; the comparison instead used the standard OpenAI Responses provider with the local API key. That is a different authentication/adapter path and is recorded as a control approximation.

### Pi local Qwen

In the corrected single full run:

- Off: 6/7 strict; `large-results` had count 7 with the correct six IDs and correct-looking but inconsistent totals.
- Only: 7/7 strict.

This differs from the older single MAF run (6/7 in both modes), consistent with the repetition-dependent behavior above. The Pi direct `discovery` run and Pi CodeMode Qwen passed in this full run, while the five-repeat focused Pi matrix exposed three pseudo-tool-call failures in Only. A one-run matrix is therefore not stable for Qwen.

### Pi GLM and DeepSeek

- Pi GLM passed all non-failure scenarios in both modes in the full run. The `failures` scenario was rerun three times after call-coverage accounting was corrected: direct 3/3, Only 2/3 strict + operational. The Only failure performed eight calls by retrying a failed node.
- Pi DeepSeek `failures`: direct 3/3, Only 2/3 over three repetitions; the Only failure retried failed calls. Its generated final JSON and ordinary `failures` aggregation were otherwise correct.

Pi's model-visible system and tool prompts differ from MAF, and Pi had QuickJS rather than djs. Provider caching and local/provider reasoning/transport behavior remain confounders.

A compact machine-readable summary is in [`data/2026-12-03-issue-1/metric-summary.json`](data/2026-12-03-issue-1/metric-summary.json). This summary only includes strict-successful times in medians/ranges and keeps failures separately.

## Live image() smoke test

A deterministic 16×16 PNG containing a solid red fill was used.

### MAF

- Model: `gpt-6-luna` through standard OpenAI Responses.
- Script called `read_marker_image()`, then `image()` with its image block.
- `ImageTracingChatClient` observed a `DataContent` with media type `image/png` in the function result, proving the provider adapter received image content rather than base64 text.
- Final answer: `Red.`

Command:

```bash
OPENAI_API_KEY=<user-secret> OPENAI_CHAT_MODEL_NAME=gpt-6-luna \
  dotnet run --project samples/MafImageSmoke -c Release
```

### Pi

- Pi 1.6.1, standard OpenAI provider, `gpt-6-luna`, same PNG and CodeMode behavior.
- The Codemode tool result contained an actual image block with `type: image`, `mimeType: image/png`, base64 image data length 108.
- Final answer: `Red.`

The Pi result is suitable as a smoke comparison. It does not prove provider wire bytes by itself; the MAF adapter check and Pi normalized tool-result block establish actual image content rather than base64 text in model-facing semantics. Fireworks Chat Completions was not used for this image test and remains recorded as unsupported/not evaluated for multimodal function results.

## Confirmed defects and priority

### Benchmark defects fixed before phase 3

1. **High — correctness dimensions were conflated.** A strict output-format failure looked like execution failure. Schema v2 and the separate scores fix this.
2. **High — the serial Off baseline overstated CodeMode's concurrency advantage.** `OffConcurrent` now isolates framework host parallelism and is verified by the ledger.
3. **High — no generated script / request trace survived in the report.** Schema v2 records it, including Qwen's broad `ALL_TOOLS` choice.
4. **Medium — MAF compare mode alternated only Off/Only.** Compare now rotates three modes.

### Confirmed production CodeMode defects

No new production CodeMode runtime defect was confirmed. The investigated failures were classified as:

- model output formatting (GLM/DeepSeek prose),
- model semantic aggregation (GLM and GPT/Pi large results),
- provider/model pseudo tool-call output (Qwen in Pi),
- model-selected discovery inefficiency and normal repeated history (Qwen MAF),
- single-run instability (Qwen session/failures and several formatting cases).

Existing documented Pi gaps remain, including QuickJS-vs-djs engine differences, declaration/search edge cases, estimated output limits and provider-specific multimodal behavior. No issue-specific evidence requires changing them before phase 3.

## Reproduction and validation

```bash
bash scripts/fetch-djs.sh
dotnet restore
dotnet build -c Release --no-restore
dotnet test -c Release --no-build \
  --report-xunit-trx --results-directory artifacts/TestResults/issue1
dotnet run --project samples/MafBenchmark -c Release --no-build -- --self-test
dotnet run --project samples/MafBenchmark -c Release --no-build -- --list
python3 -m py_compile samples/PiBenchmark/run.py
```

Final local validation:

- Release build: passed, 0 warnings.
- Tests: 73/73 passed.
- Seven reference scripts/self-tests: 7/7 passed.
- Benchmark catalogue and console help: passed.
- Pi adapter: loaded and executed with Pi 1.6.1.

Representative live commands:

```bash
# MAF controls (keys omitted)
OPENAI_API_KEY=... OPENAI_CHAT_MODEL_NAME=gpt-6-luna \
  dotnet run --project samples/MafBenchmark -c Release -- parallel compare --repeat 3
OPENAI_API_KEY=... OPENAI_BASE_URL=https://api.fireworks.ai/inference/v1 \
  OPENAI_CHAT_MODEL_NAME=accounts/fireworks/models/glm-5p3-flash \
  dotnet run --project samples/MafBenchmark -c Release -- orders compare --repeat 3
OPENAI_API_KEY=<local-provider-key> OPENAI_BASE_URL=https://llama.catherder.eu/v1 \
  OPENAI_CHAT_MODEL_NAME=qwen3.8-flash-next-iq3_s \
  dotnet run --project samples/MafBenchmark -c Release -- discovery only --repeat 5

# Pi comparison
python3 samples/PiBenchmark/run.py discovery compare \
  --provider llama.cpp --model qwen3.8-flash-next-iq3_s \
  --thinking off --repeat 5 --out artifacts/benchmarks/pi-qwen-discovery.json
```

## Skips and remaining uncertainty

- Full three-repeat Pi matrices for every provider/scenario were not run; the prioritized Qwen discovery, GLM full/priorities, DeepSeek failures and GPT control were completed.
- GPT `openai-codex` was unavailable due usage limits. Standard OpenAI Responses was used for both Pi text and image controls; this is a transport/authentication difference from Codex.
- The single full Pi GLM run had several unusually slow 50–99 second requests while other repeats took seconds. The report avoids interpreting these as comparable CodeMode speedups.
- Pi's five-run Qwen discovery failures are strongly suggestive of a provider/model tool-call emission problem, but could not be isolated from Pi's grammar and prompt template without changing the adapter. A future provider-level raw-request capture would resolve it further.
- Raw local reports remain intentionally under Git-ignored `artifacts/benchmarks/`. The committed metric summary and representative traces contain no credentials or private data.

## Suggested phase-3 comment

Proceed to runtime hardening. The required benchmark refinements are complete, and no evidence-backed djs/CodeMode correctness defect from this matrix blocks phase 3. Before interpreting performance as product guidance, keep strict, semantic and operational results separate and retain OffConcurrent as the direct baseline.
