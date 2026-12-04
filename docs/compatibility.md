# Model-facing compatibility

Status: design requirements. See [Pi compatibility status](pi-compatibility-status.md) for implemented features and known differences. The selected upstream Pi commit is the reference for syntax and semantics.

## Goal

Given the same tool catalogue, a script generated for Pi should execute unchanged in CatHerder.Agents.CodeMode and produce equivalent results. Preserve model-facing tool descriptions and instructions wherever possible. Do not introduce a new script dialect.

Compatibility includes:

- Tool name, description and argument schema.
- Generated TypeScript tool declarations, names, namespaces and discovery output.
- Global functions, values, output formatting and error behavior.
- Async calls, promise ordering and cancellation behavior.
- Session store scope and commit/rollback semantics.
- Inline/deferred tool exposure and execution options.

## Proposed API surface

| Interface | Purpose |
|---|---|
| tools.* | Invoke registered, authorized tools |
| ALL_TOOLS | Enumerate discoverable tools |
| searchTools() | Find relevant tools |
| describeTool() | Obtain the tool declaration |
| describeNamespace() | Obtain declarations for a tool group |
| text() | Emit text or structured values to the model |
| image() | Emit supported images |
| console.log() | Emit diagnostic or model output according to upstream behavior |
| exit() | End the script successfully |
| store() / load() | Persist session-scoped data |
| Promise.all() / Promise.allSettled() | Compose concurrent operations |
| models.* | Optional specialized model services |
| // @options: | Script options, subject to upstream compatibility |

Confirm exact signatures, synchronous versus asynchronous behavior, return types, argument validation and availability from upstream before implementation. Do not expose optional model services until the host implements and authorizes them. Do not silently claim unsupported features.

## Illustrative scripts

The following are examples of the intended model experience, not implementation code or tested upstream fixtures.

    const matches = await searchTools("search project documents");
    text(matches);
    text(await describeTool(matches[0].name));

    const results = await tools.search_documents({ query: "architecture" });
    const documents = await Promise.all(
        results.map(x => tools.read_document({ id: x.id }))
    );
    store("documents", documents);
    text(documents.map(x => ({ id: x.id, title: x.title })));

Tool names and schemas are supplied by the host. Only selected output should enter the model context. A result returned to the script is not automatically a result returned to the model.

## Transport

The target tool name is codemode. Prefer free-form script input for providers that support it, if that matches upstream Pi. Standard Microsoft.Extensions.AI AIFunction calls use schema-based JSON arguments; a code string property is an acceptable transport fallback. Keep the script content unchanged.

Record the difference in the generated tool description and test each supported provider. Do not require provider-specific changes to MAF for the MVP.

## Tool exposure

Proposed modes, subject to verification against Pi:

| Mode | Behavior |
|---|---|
| Off | Direct tools only |
| On | Direct tools and CodeMode |
| Only | CodeMode for eligible tools |

Also support per-tool direct, scripted and deferred exposure. Define how names collide, how namespace names are normalized and whether direct-only tools appear in discovery. The model must not discover or invoke tools outside the caller's permissions.

Render declarations from each tool's JSON Schema. Preserve required properties, descriptions, types, enums, optional values and structured output where known. Test complex schemas and document unsupported cases.

## State and output

Scope stored data to the authenticated tenant, user, agent, session and branch as applicable. Follow upstream transaction semantics: commit store changes after successful execution; roll back on failure. Do not confuse rollback of session data with rollback of external tool operations.

Set limits for store size. Do not limit output size or items; truncate what the model sees instead. Retain structured values internally until output is necessary. Support image output only when the agent transport can represent it.

## Compatibility strategy

Pin a Pi source commit and djs source commit. Capture upstream model-facing descriptions and test fixtures at those revisions. Review licenses before reusing source or prompts. Compare scripts, discovery declarations, output and error behavior against the upstream implementation. Document every intentional difference. Prefer compatibility tests over maintaining a hand-written description of Pi semantics.

Sources: [Pi Codemode](https://github.com/earendil-works/pi/tree/main/packages/codemode), [Pi docs](https://docs.pi.dev/latest/codemode), [djs Pi adapter](https://github.com/earendil-works/djs/blob/main/js/pi/vm.ts).
