# Live-model benchmark results — 3 December 2026

## Scope

The complete `MafBenchmark` suite was run after updating to repository commit `420d4c6`.

Validation completed before the live runs:

- Release build: passed with 0 warnings
- xUnit/Microsoft.Testing.Platform: 69/69 passed
- Benchmark self-test: 7/7 passed

Each live model ran all seven scenarios in `compare` mode (`Off` followed by `Only`) with one repetition. `Off` exposes every original function directly. `Only` exposes CodeMode with no direct functions. Every run used fresh fixtures, sessions and CodeMode sessions where applicable.

These are single-run measurements, not statistical benchmarks. Correctness is checked before interpreting request counts, token usage or latency. The strict scorer accepts only the requested JSON value (or a single JSON fence), checks required and forbidden tool coverage, and preserves array order.

## Aggregate results

| Model | Transport | Off correct | Off requests | Off total time | Only correct | Only requests | Only total time |
|---|---|---:|---:|---:|---:|---:|---:|
| OpenAI `gpt-6-luna` | Responses | 7/7 | 23 | 50.98 s | 7/7 | 17 | 31.49 s |
| Fireworks `glm-5p3-flash` | Chat Completions | 7/7 | 24 | 34.38 s | 5/7 | 22 | 23.08 s |
| Fireworks `deepseek-v4p1-flash-1017` | Chat Completions | 3/7 | 24 | 23.98 s | 2/7 | 23 | 22.19 s |
| Strata `qwen3.8-flash-next-iq3_s` | Chat Completions | 6/7 | 22 | 141.69 s | 6/7 | 26 | 109.72 s |

For the token accounting below, the first value is provider-reported input tokens and the second is output tokens. Missing usage would be represented as unknown by the runner, but all four runs reported usage.

| Model | Off tokens | Only tokens | Off median time | Only median time |
|---|---:|---:|---:|---:|
| OpenAI `gpt-6-luna` | 26,997 / 1,349 | 17,517 / 1,103 | 7.80 s | 3.92 s |
| Fireworks `glm-5p3-flash` | 43,852 / 1,969 | 18,066 / 2,106 | 3.88 s | 3.27 s |
| Fireworks `deepseek-v4p1-flash-1017` | 50,193 / 2,316 | 24,766 / 2,303 | 3.24 s | 3.17 s |
| Strata `qwen3.8-flash-next-iq3_s` | 50,519 / 4,468 | 43,163 / 2,777 | 17.24 s | 15.51 s |

## Scenario outcomes

`P` means the answer and tool coverage passed. `F` means the strict scorer rejected the run.

| Scenario | GPT-6 Luna Off | GPT-6 Luna Only | GLM Off | GLM Only | DeepSeek Off | DeepSeek Only | Strata Qwen Off | Strata Qwen Only |
|---|:---:|:---:|:---:|:---:|:---:|:---:|:---:|:---:|
| orders | P | P | P | F | F | F | P | P |
| discovery | P | P | P | P | P | F | P | P |
| large-results | P | P | P | P | P | F | P | P |
| dependencies | P | P | P | P | F | F | P | P |
| parallel | P | P | P | F | F | F | P | P |
| failures | P | P | P | P | F | P | P | F |
| session | P | P | P | P | P | P | F | P |

## Findings

### OpenAI GPT-6 Luna

- Only model to pass all 14 Off/Only runs.
- CodeMode reduced model requests from 23 to 17.
- It completed the same scenarios in 31.49 s total versus 50.98 s for direct tools.
- The largest direct-tool effect was in `dependencies`: five requests and 8.54 s Off versus two requests and 3.41 s Only.
- In `parallel`, CodeMode retained the expected concurrency: 24 peak simultaneous host calls versus 1 in direct mode.

### Fireworks GLM-5.3 Flash

- Passed every direct-tool scenario and 5/7 CodeMode scenarios.
- The two CodeMode failures (`orders` and `parallel`) had the correct tool calls and correct final JSON values, but the model added prose before a JSON fence. The strict output contract rejected those answers as not being a single valid JSON value.
- CodeMode reduced total requests from 24 to 22 and total elapsed time from 34.38 s to 23.08 s.
- `discovery` showed a large input-token reduction: 24,227 input tokens Off versus 3,087 Only.
- `parallel` reached 24 peak CodeMode host calls versus 1 direct-tool call at a time.

### Fireworks DeepSeek V4.1 Flash 1017

- Correct tool usage occurred in failed scenarios, but most failures were caused by extra prose or a fenced value rather than the single JSON value required by the benchmark.
- Direct mode passed `discovery`, `large-results` and `session`.
- CodeMode passed `failures` and `session`.
- Because 9 of 14 runs failed strict output scoring, aggregate latency and request reductions should not be treated as successful benchmark gains for this model.

### Strata Qwen3.8 Flash Next IQ3_S

- Passed 6/7 scenarios in each mode.
- Direct mode failed `session`: the model did not call the required calibration tool and returned the same placeholder object in both turns.
- CodeMode failed `failures`: it made an extra prohibited repeat call and returned a tool-call transcript before the correct JSON, violating the output and coverage checks.
- The local server was substantially slower than the cloud runs in this sample, but 109.72 s in CodeMode was lower than 141.69 s with direct tools.
- The CodeMode `discovery` run required six requests and 54,697 accumulated model-visible tool-result characters. This was higher than direct mode and warrants investigation; it contrasts with the strong reduction seen for other models.

## Cross-model observations

1. CodeMode enables real host-level parallelism. Across GPT-6 Luna, GLM and Qwen, the `parallel` CodeMode runs reached 24 concurrent host calls; direct function mode reached 1.
2. Request-count and latency gains are clearest when the model follows the generated-code workflow in one or two requests. GPT-6 Luna showed the strongest consistent result.
3. Strict final-answer formatting is a meaningful compatibility difference. GLM and DeepSeek often computed the correct result but failed because they added explanation around JSON.
4. Large catalogue discovery generally moved much less tool declaration data into the model. This was especially visible in GPT-6 Luna and GLM, while Qwen's multi-request CodeMode discovery behavior needs further review.
5. These runs validate the benchmark harness and show promising model-dependent behavior, but one repetition per model is insufficient for a stable performance ranking.

## Reproduction

The benchmark application documents its scenarios and flags in `samples/MafBenchmark/README.md`. The runs used the equivalent of:

```bash
dotnet run --project samples/MafBenchmark -c Release --no-build -- all compare \
  --out artifacts/benchmarks/<result-name>.json
```

Provider keys were read from the local CatHerder.Web user-secrets store. The raw JSON reports are intentionally kept under the Git-ignored `artifacts/benchmarks/` directory and are not part of this commit.
