# Upstream Pi benchmark comparison

This directory is a reproduction adapter for comparing the live MAF benchmark with the installed Pi Coding Agent. It is intentionally separate from the production library.

## Environment

The comparison is designed for Pi 1.6.1 (`pi --version`) with its built-in QuickJS CodeMode backend. The local pinned .NET reference target remains Pi commit `9f9eb42d977966e375cc42ec8cf432b32012dab3`; installed Pi 1.6.1 is not assumed to have the exact same implementation, transport, model prompt or APIs.

The adapter uses:

- `benchmark-tools.ts`: a Pi extension registering the same seven synthetic fixture tool sets, schemas, data and tool behavior.
- `run.py`: an RPC runner that records assistant calls, generated CodeMode scripts, nested tool calls/status, usage, answers and separate strict/semantic/operational scoring.
- `.pi/settings.json`: `codemode.mode = "only"` so `Only` runs hide callable direct tools. `run.py` disables built-ins, MCP, skills, prompt templates, themes, context files and unrelated extensions.

Differences from the MAF benchmark are recorded rather than hidden. Pi uses its own coding-agent system prompt machinery, QuickJS backend, raw JavaScript tool transport, live provider adapters and tool execution engine. The TypeScript extension exposes equivalent synthetic contracts, but it is not a byte-for-byte clone of the .NET AIFunction catalogue.

## Run

Run from the repository root with a provider already configured in Pi:

```bash
# Local Strata/llama.cpp Qwen
python3 samples/PiBenchmark/run.py all compare \
  --provider llama.cpp \
  --model qwen3.8-flash-next-iq3_s \
  --thinking off \
  --repeat 3 \
  --out artifacts/benchmarks/pi-qwen-all.json

# Fireworks
python3 samples/PiBenchmark/run.py all compare \
  --provider fireworks \
  --model accounts/fireworks/models/glm-5p3-flash \
  --thinking off \
  --out artifacts/benchmarks/pi-glm-all.json
```

`compare` alternates Off and Only. `off` exposes the original synthetic tools directly. `only` exposes them as CodeMode-callable tools and hides their direct declarations. Every process gets a fresh scenario fixture and ephemeral session. The two `session` prompts run in the same Pi process/session.

Prioritize a subset when provider budgets are limited:

```bash
python3 samples/PiBenchmark/run.py discovery compare \
  --provider llama.cpp --model qwen3.8-flash-next-iq3_s --repeat 5 \
  --thinking off --out artifacts/benchmarks/pi-qwen-discovery.json

python3 samples/PiBenchmark/run.py orders only \
  --provider fireworks --model accounts/fireworks/models/glm-5p3-flash \
  --thinking off --out artifacts/benchmarks/pi-glm-orders.json

python3 samples/PiBenchmark/run.py parallel only \
  --provider fireworks --model accounts/fireworks/models/glm-5p3-flash \
  --thinking off --out artifacts/benchmarks/pi-glm-parallel.json

python3 samples/PiBenchmark/run.py failures compare \
  --provider fireworks --model accounts/fireworks/models/deepseek-v4p1-flash-1017 \
  --thinking off --repeat 3 --out artifacts/benchmarks/pi-deepseek-failures.json
```

The runner writes ignored JSON reports under `artifacts/benchmarks/` and returns exit code 1 for strict or operational failures. Reports include semantic success separately.

## OpenAI control model

Pi's installed `openai-codex` provider was available but reached its Codex usage limit during this investigation. A standard OpenAI Responses run can be performed when that provider has credentials:

```bash
pi auth check --provider openai --json
python3 samples/PiBenchmark/run.py all compare \
  --provider openai --model gpt-6-luna --thinking off \
  --out artifacts/benchmarks/pi-openai-gpt6-luna-all.json
```

Record provider, transport, authentication type and availability in the result report. The benchmark runner deliberately does not persist API keys.

## Multimodal smoke

The extension also has an `image-smoke` tool set. It returns a deterministic 16×16 red PNG. Run it with a provider that supports image function results and then execute `image()` inside CodeMode. The direct command is easier to audit than `run.py` because `run.py` only models the seven text scenarios.

The command used for the documented Pi result is recorded in `docs/benchmarks/2026-12-03-issue-1-follow-up.md`; the model must answer “Red.” and the trace must contain an actual `image/png` block, not base64 text.

## Credentials and raw traces

Never commit API keys, credential files or unredacted provider headers. The fixtures and tools are synthetic. Raw reports under `artifacts/` are Git-ignored by design; this repository commits the sanitized summary and reproduction adapter instead.
