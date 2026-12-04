# CatHerder integration benchmark handoff

Issues #1, #3, #4, #5 and #6. Run the live comparisons locally with your available models and provider budgets. No real credentials are needed for CI.

## Preparation

```bash
git pull
bash scripts/fetch-djs.sh
bash scripts/fetch-gemini-provider.sh
dotnet build -c Release
dotnet build samples/MafProviderBenchmark -c Release
dotnet run --project samples/MafBenchmark -c Release -- --self-test
dotnet run --project samples/MafBenchmark -c Release -- --inspect
dotnet run --project samples/MafProviderBenchmark -c Release -- --self-test
```

Both runners use schema v3, the same fixtures and current score dimensions. OffConcurrent is the primary baseline. Compare includes On, Only, and the original serial Off. Direct baselines expose the complete catalogue; On uses the specified exposure, Only exposes CodeMode. The nested dispatcher logs attempted nested invocation names; model call traces distinguish direct and script requests and detect calls to unavailable tools.

## Live priorities

1. Run the baseline profile on small and search-fetch with the same models as CatHerder, including Haiku (native Anthropic Messages), GLM, Qwen and a strong control. Use compare and three repetitions where practical. Include orders and discovery for complex and large catalogues.
2. Run both Gemini APIs with the same Gemini model and same prompts: gemini-generate and gemini-interactions. Run native Anthropic and OpenAI Responses/free-form if not already completed.
3. Compare short and combined independently against baseline, in On and Only. Use compact (both) if neither reduces correctness. No need to rerun Off for each profile.
4. Compare discovery with baseline on the 100-tool fixture, particularly Qwen. Check extra describeTool requests, total tokens, actual result characters and failures.
5. If budget permits, run all nine scenarios under the best profile and repeat inconsistent results. Record skipped runs.

Example commands (set the actual model IDs and API keys in the local environment):

```bash
dotnet run --project samples/MafProviderBenchmark -c Release -- \
  anthropic "$HAIKU_MODEL" search-fetch compare --repeat 3 --out artifacts/benchmarks/haiku-search-baseline.json
dotnet run --project samples/MafProviderBenchmark -c Release -- \
  anthropic "$HAIKU_MODEL" search-fetch on --profile short --repeat 3 --out artifacts/benchmarks/haiku-search-short.json
dotnet run --project samples/MafBenchmark -c Release -- \
  discovery only --profile discovery --repeat 3 --out artifacts/benchmarks/discovery-compact.json
```

Record provider, API transport, exact model/version, reasoning and caching settings, quantization for local models, revision, profile and repetitions. Compare strict/semantic/operational correctness and attempts to call script-only tools directly before comparing successful-run times and token usage. Preserve sanitized reports and representative traces. No credentials or private application data. Do not interpret synthetic script success as live model success. Do not enable experimental profiles by default without evidence.

## Compatibility decisions

- CodeModeTool.Declared is now a non-positional init property. Existing ten-argument constructor and deconstruction are preserved. If your source used the new positional Declared parameter from 87eb3bb, change to an object initializer.
- Direct tools in On retain original identity, argument schemas, and a compact alias/output-type list. Correct the dispatcher return value to match the advertised schema. No separate output override or automatic coercion is introduced.
- Compact profiles are independent, opt-in experiments. Discovery changes the meaning of description only when CompactDiscovery is true. Full declarations remain available through describeTool.
- Runtime hardening issue #2 C4–C6 is outside this integration follow-up.

## Report back

Update #1 with results and #3/#4/#6 with conclusions. Include exact commands, JSON files, successful medians/ranges, input/output tokens, description sizes, tool routes, correctness failures, and provider-specific problems. Recommend adoption or rejection for each profile. Keep defaults unchanged until reviewed.
