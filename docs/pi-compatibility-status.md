# Pi compatibility status

Reference: [Pi revision 9f9eb42](https://github.com/earendil-works/pi/tree/9f9eb42d977966e375cc42ec8cf432b32012dab3).
Runtime: djs 0.3.1, ABI 18, Wasmtime .NET.
Date: 2026-12-03.

## Implemented in the compatibility phase

- TypeScript declarations for primitives, object properties, optional fields, arrays, tuples, literals, unions, intersections, local references and common constraints. Include property descriptions and prompt guidelines. Fall back to less detailed declarations when the character budget is exceeded.
- Field-weighted BM25 discovery: exact and suffix name matches, coverage, name/description/schema/namespace weights, camel-case splitting, English stop words and singularization. Keep catalogue order for ties.
- Namespace description, instructions and aliases, including deferred tools. Round-robin inline allocation across namespace groups by estimated token budget. Deferred tools do not consume the inline budget.
- Read-only script globals, text/console formatting, Pi-style output header, text numbering and failure call summaries. Nested arguments and results are not included in the failure summary.
- Optional image() accepting a base64 data URI, image_url wrapper or image block. Return AIContent with actual DataContent to compatible providers. Reject remote URLs and unsupported signatures. Maintain per-image and aggregate limits.
- Selected reference assertions adapted from Pi and runtime integration tests. Preserve existing AIFunction and MAF integration, session storage, execution limits and dispatcher authority.

The C# adaptations include the upstream MIT notice in THIRD-PARTY-NOTICES.md.

## Intentional differences and outstanding verification

| Area | Difference |
|---|---|
| Tool transport | The ordinary AIFunction code string remains the portable contract. No provider-specific raw/custom grammar transport has been added. |
| Engine | djs, not Pi's current QuickJS backend. Full ECMAScript and upstream fixture parity is not claimed. |
| Declaration renderer | Bounded recursion, reference expansion and node counts. JSON literal formatting and extreme/malformed schemas may differ. Not a schema validator. |
| Discovery | .NET regex word segmentation rather than Intl.Segmenter for non-ASCII text. Search limits remain host-controlled. |
| Name collisions | Reject ambiguous normalized tool aliases rather than selecting the first tool. |
| Direct tools in On mode | Preserve the original AIFunction instance; do not rewrite its description or wrap its identity. Pi appends the script name and resolved output type to each declared tool description. Here the codemode description lists the script names, native names when different, and resolved output types together. Neither repeats input declarations. CodeModeTool.Declared is a non-positional init property. |
| Discovery line | Described only when a callable tool is unlisted (deferred or over the inline budget); Pi always describes it. |
| Missing tool members | Unknown members may be undefined instead of Pi's diagnostic proxy error. |
| Prompt | Adapt the intro to djs, JSON transport, session scope and enabled capabilities. Do not advertise unavailable APIs. |
| Errors | Tool exception messages reach the script, as they reach the model on a direct call. Error stack and exact JS error classes are not identical. Call cancellation is cooperative. |
| Output | Estimated character-based token budget, not exact tokenization. No implicit temp files for long output or images. |
| Images | Opt-in. Signature checks are not complete decoding. Verify live provider handling; do not send images through incompatible text-only transports. |
| models.* | Deferred. Requires explicit model catalogue, credential and quota integration. |
| Snapshots/replay | Deferred. |
| Security | Functional limits and isolation tests only. No independent security assessment. |

## Reference tests

The tests in PiDeclarationCompatibilityTests and PiModelCompatibilityTests use selected expected results from the pinned source and additional behaviour checks. Existing runtime, sandbox, function and MAF tests remain in the suite.

This is a model-facing compatibility improvement, not a complete port of Pi. The next verification is to rerun the live console sample with the same models and add broader differential fixtures for remaining behavioural differences.

The opt-in compact instruction, grouped declaration and compact discovery profiles are deliberate experiments beyond the pinned Pi prompt contract. Defaults retain individual declaration wrappers and full discovery declarations. Compact discovery changes the meaning of the description field only when explicitly enabled; describeTool remains unchanged.
