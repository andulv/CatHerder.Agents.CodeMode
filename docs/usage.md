# Use CodeMode

Status: initial implementation, suitable for development and integration experiments. Not a production security claim.

## Build

Install the .NET 11 SDK. Run these commands from the repository root:

    bash scripts/fetch-djs.sh
    dotnet test

The script obtains the pinned djs 0.3.1 WASM binary from its npm distribution. It does not execute npm code or require Node.js or Rust. The application must supply the path to the trusted WASM artifact. The library checks ABI 18 and the pinned heap layout at runtime.

## Console sample

See the [MAF console sample](../samples/MafConsole/README.md) for a runnable live-model comparison of direct calls and CodeMode.

## Register an AIFunction with MAF

The library depends on Microsoft.Extensions.AI, not on MAF. The integration test uses Microsoft.Agents.AI 1.28.0. An ordinary AIFunction is sufficient for initial MAF integration.

Example for an application that has already authorized its tools:

```csharp
using CatHerder.Agents.CodeMode;
using CatHerder.Agents.CodeMode.Djs;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

using var runtime = new DjsRuntime("artifacts/djs/djs.wasm");
var doubleValue = AIFunctionFactory.Create(
    (int value) => value * 2, "double_value", "Double an integer.");
var session = new CodeModeSession();

var tools = CodeModeFunction.CreateLoadout(
    runtime,
    [new(doubleValue)],
    CodeModeFunction.InvokeDirectAsync,
    CodeModeMode.Only,
    session: session);

var agent = new ChatClientAgent(chatClient, tools: tools.ToList());
```

The direct dispatcher in this example is an explicit opt-in for the harmless local test function. For real tools, supply the application's existing authorized dispatcher. The delegate receives the original AIFunction, nested arguments, outer AIFunctionArguments and cancellation token. Use the outer invocation context to check identity, permissions, approval, validation, audit and quotas. Do not use direct invocation when these controls live in agent middleware.

Create the tool catalogue for the authorized session or turn. Rebuild it when permissions or available tools change. Do not share a CodeModeSession across tenants, users or branches. A DjsRuntime can reuse the compiled module across executions; dispose it after all executions have ended. Bound aggregate concurrency in the application.

## Model-facing example

```javascript
const matches = await searchTools("double an integer");
const declaration = await describeTool(matches[0].name);
text(declaration);
const value = await tools.double_value({value: 21});
return value;
```

The tool is called codemode. Standard AIFunction transport accepts a JSON object with one code string property. The string contains the raw JavaScript body, not a code fence. Top-level await and return work.

## Exposure

- Off: expose direct tools only.
- On: expose direct tools and codemode. The codemode description names the direct tools in one line ("Declared tools that scripts can also call") instead of repeating their declarations, so On costs little more than the fixed description.
- Only: expose codemode only. Its description lists the direct tools as script-only tools.

A tool can have Direct, CodeMode or Deferred exposure. Deferred tools remain discoverable through ALL_TOOLS and discovery functions, but do not appear in the codemode description. The initial inline description budget is 3000 estimated tokens. A namespace can group tools. The description mentions the discovery functions only when a callable tool is unlisted (deferred, or over the inline budget). A script may still start with an `@options` line to lower the host's limits; the description does not mention it.

Constructing CodeModeFunction directly lists every non-deferred tool as a script-only tool. Use CreateLoadout(On) when the same tools are also declared to the model.

## Session store

Pass a new CodeModeSession per session or branch to obtain an in-memory transactional store. Omit it for script-local state. To persist the values with the agent session (so they survive a reload, a model switch or a new session), call CodeModeSession.Snapshot() after a run and Restore(values) when the session or its successor is loaded; the values are plain JSON. For any other arrangement, use CodeModeSandbox directly with the host's JSON snapshot and apply StoreWrites only when Ok is true. External tool side effects are not rolled back.

## Limits

CodeModeOptions configures the model output truncation (MaxModelOutputChars), store and inline declaration limits. DjsOptions configures time, heap, WASM memory and source size. Fuel (CPU work), the number of host calls (total or concurrent), the script's output and the size of host results are not limited: the deadline stops a runaway script, and the host's dispatcher owns tool policy (add throttling there if a tool needs it). A script may request a smaller timeout and output budget via its first-line @options directive. It cannot raise the host's limits.

The model sees the script output truncated to MaxModelOutputChars (head and tail are kept). Output tokens are estimated at four characters per token; truncated content is not written to a temporary file. A tool's exception message reaches the script, as it would reach the model on a direct call; the dispatcher should not put secrets in exception messages.

## Implemented scope and differences

The implementation provides JSON-compatible tools, alias normalization, ALL_TOOLS, field-weighted BM25 search, describeTool, describeNamespace, TypeScript declarations, text, console, exit, return, transactional store/load, concurrent tool calls, execution limits and the standard AIFunction adapter. See [Pi compatibility status](pi-compatibility-status.md) for the pinned reference and remaining differences.

The implementation follows the documented behavior of upstream Pi commit 9f9eb42d977966e375cc42ec8cf432b32012dab3 and djs source commit 21eda41a0258f8a9501971e0ecf0936f5e5fecdc. The model-facing description is adapted for the available features and JSON transport. It is not a byte-for-byte port. The declaration renderer and field-weighted search ranker are adapted from upstream Pi. Selected reference fixtures are in the test suite; complete upstream differential testing remains outstanding.

Optional image() output is available for providers supporting multimodal function results. Not implemented: models.*, full upstream fixture parity, exact token-based output truncation, provider-specific free-form tool transport, durable snapshots/replay, automatic MAF context-provider registration, or application-specific authorization/middleware adapters. The user reported successful live text-only sample runs with GPT-6 Luna and Fireworks GLM-5p3-Flash; the new multimodal transport has not been tested against a live provider. No public multi-tenant deployment has been tested.

## Tests

The tests cover the original djs viability probe, runtime round trips with Unicode and structured data, parallel calls, cancellation, the deadline, unlimited CPU work, host calls, output and host result size, fresh VM isolation, the scripting API, discovery, output, store rollback, early exit, deferred exposure, and the Microsoft.Extensions.AI/MAF invocation path using a deterministic fake client. The GitHub Actions workflow builds and tests the solution on Linux x64.

## Image output

Set `new CodeModeOptions { EnableImages = true }` only when the selected chat provider supports image content in function results. For example:

```csharp
var tools = CodeModeFunction.CreateLoadout(runtime, catalogue, dispatcher,
    CodeModeMode.Only, options: new CodeModeOptions { EnableImages = true },
    session: new CodeModeSession());
```

The script can call `image(dataUrl)`, `image({ image_url: dataUrl })`, or `image({ type: "image", data: base64, mimeType: "image/png" })`. It cannot retrieve a remote URL. The host checks base64, media signatures and per-image bytes. It detects the media type from the bytes rather than trusting the declared type. These checks do not constitute full image decoding or validation.

With image output, CodeModeFunction returns a collection of AIContent items including DataContent. Without images it continues to return a string. Do not enable images for Chat Completions or other transports unless you have verified that the adapter forwards image function results correctly. The Microsoft.Extensions.AI.OpenAI 10.11.1 Responses adapter has explicit support for IEnumerable<AIContent> function results. Test with the actual model before deployment.

No temporary files are written by this feature. File access remains an explicit host capability.

## Diagnostics

See [CodeMode diagnostics](diagnostics.md) for the ActivitySource, Meter, trace hierarchy and resource measurements. The host controls collection and export.

## Nested return values

The declared Promise<T> uses AIFunction.ReturnJsonSchema (or CodeModeTool.OutputSchema for the low-level API). The dispatcher must return the actual JSON-compatible value described by that schema. CodeMode serializes the returned value; it does not parse strings as JSON objects, coerce types, or validate every return value against the schema. An object schema does not make a text-returning MCP adapter return an object. The host must extract structured MCP results or declare a string result.

- A dispatcher that returns an object such as `new { value = 42 }` lets scripts read `result.value`.
- A dispatcher that returns the string `"{\"value\":42}"` gives scripts a string, not an object. Use a string schema or correct the dispatcher.
- A missing schema is described as unknown. A null return is JSON null. Exceptions are recoverable host errors whose message reaches the script (unless the enclosing execution is cancelled).

On mode lists resolved return types for directly declared tools, since native function declarations may omit the return schema. The original AIFunction remains unchanged. For now, correct the function's return schema at the host boundary rather than adding an independent override.

## Experimental compact descriptions and discovery

The defaults retain the current reference format. The independent options CompactInstructions, CompactDeclarations and CompactDiscovery support controlled comparisons. CompactDeclarations groups selected signatures per namespace, preserving descriptions, guidelines and schema types. CompactDiscovery keeps the result shape (name and description) but changes description to a short semantic description (up to 256 characters plus truncation marker). This also applies to ALL_TOOLS. Use describeTool(name) for the unchanged full declaration. Ranking, capabilities and authorization do not change. Do not enable this option if scripts rely on declarations in discovery entries. These options are experimental; live-model comparisons determine whether any should become the default.
