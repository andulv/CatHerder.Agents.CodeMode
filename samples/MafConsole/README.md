# MAF console sample

This sample follows the local-function pattern of Microsoft's [Agent_Step03_UsingFunctionTools sample](https://github.com/microsoft/agent-framework/blob/cbee9460270b24fb915863aece85ca80678b617e/dotnet/samples/02-agents/AgentProviders/foundry/Agent_Step03_UsingFunctionTools/Program.cs).
It uses the ordinary MAF ChatClientAgent with an OpenAI IChatClient instead of the Foundry service, and two local functions with fixed data.

## Run

From the repository root:

```bash
bash scripts/fetch-djs.sh
export OPENAI_API_KEY="your-api-key"
export OPENAI_CHAT_MODEL_NAME="gpt-5.4-mini"
dotnet run --project samples/MafConsole -- compare
```

The default OpenAI endpoint uses the Responses API, which supports tool calling on current reasoning models. For an OpenAI-compatible endpoint, set OPENAI_BASE_URL to the API base URL (normally ending in /v1) and set OPENAI_CHAT_MODEL_NAME to an available model. In that configuration the sample uses the chat-completions API, which the endpoint must provide with function calling. Use the key required by that endpoint. For a local server that does not require authentication, a dummy key can be used. Do not send an OpenAI key to a third-party endpoint.

Modes:

| Mode | Tools exposed to the model |
|---|---|
| off | The two original AIFunction tools |
| on | The two original tools and codemode |
| only | codemode only |
| compare | Run off and only using separate sessions |

Example custom prompt:

```bash
dotnet run --project samples/MafConsole -- only "Find the coldest city from list_cities using get_weather."
```

Use --help to check the CLI without credentials. The off mode does not require the djs artifact.

## What to observe

The default prompt requires one list call followed by six independent weather calls, then filtering and sorting. The expected answer is Praia (27 C), followed by Las Palmas (23 C). All data is fictional.

In off mode, the model normally needs one request to discover the cities, another to call get_weather, and a final request to answer. Some providers/models may make additional requests. In only mode, a good script can call list_cities, call get_weather in parallel with Promise.all, and return the selected two rows in a single CodeMode call, followed by the final model request. This is an expected pattern, not a guaranteed result.

The sample prints model-facing tool calls and results, generated JavaScript, local tool starts/finishes, model request count, local call count, provider-reported input/output tokens (or "not reported"), and agent wall time. The compare mode uses the same prompt, model and local data for both runs. Module initialization and process startup are outside the timing; model variability, caching and request ordering affect results.

These logs are useful for development only. They are not a production telemetry or redaction policy. Use trusted local mock tools only.

## Integration

In Program.cs the key difference is whether the local AIFunctions are registered directly or passed through CodeModeFunction.CreateLoadout. MAF runs the tool invocation loop in both cases. CodeMode uses Wasmtime and djs in the same process. The sample creates a separate CodeModeSession for each run. No MAF code changes are required.

The dispatcher is CodeModeFunction.InvokeDirectAsync because the sample tools are harmless and read-only. In a real application use the authorized host dispatcher instead.

The sample is compiled by CI. Live provider execution is manual and requires the user's API credentials. No secrets are needed in GitHub Actions.
