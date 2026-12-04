using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;

namespace CatHerder.Agents.CodeMode;

/// <summary>
/// Pi-style scripting over an explicit, authorized tool catalogue.
/// The caller supplies the tool dispatcher and session state; the sandbox never grants tool permissions.
/// </summary>
public sealed class CodeModeSandbox
{
    private readonly DjsRuntime _runtime;
    private readonly CodeModeCatalog _catalog;
    private readonly CodeModeOptions _options;
    private readonly JsonElement _catalogueData;

    public CodeModeSandbox(DjsRuntime runtime, IEnumerable<CodeModeTool> tools, CodeModeOptions? options = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        ArgumentNullException.ThrowIfNull(tools);
        _options = options ?? new();
        _options.Validate();
        _catalog = new CodeModeCatalog(tools.Select(t => t with
        {
            InputSchema = CloneSchema(t.InputSchema),
            OutputSchema = CloneSchema(t.OutputSchema),
            Guidelines = t.Guidelines?.ToArray(),
            NamespaceAliases = t.NamespaceAliases?.ToArray()
        }));
        _catalogueData = JsonSerializer.SerializeToElement(_catalog.Entries.Select(e =>
            new { name = e.Tool.Name, id = e.Id, description = CodeModeCatalog.DiscoveryDescription(e, _options.CompactDiscovery) }));
    }

    private static JsonElement CloneSchema(JsonElement schema)
        => schema.ValueKind == JsonValueKind.Undefined ? default : schema.Clone();

    /// <summary>
    /// The model-facing description. It lists the tools that are neither deferred nor declared
    /// directly, within the inline budget; declared tools are named in one line. The discovery
    /// globals are described only when some callable tool is not listed and not declared.
    /// </summary>
    public string CreateDescription(bool persistentStore = false)
    {
        var groups = _catalog.Entries.Where(e => !e.Tool.Deferred && !e.Tool.Declared)
            .GroupBy(e => e.Tool.Namespace ?? "").OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (Name: g.Key, Entries: g.Select(e => (Entry: e,
                Section: _options.CompactDeclarations ? SchemaDeclaration.CompactMember(e.Tool, e.Id) :
                    $"### `{e.Id}`" + (e.Id == e.Tool.Name ? "" : $" (`{e.Tool.Name}`)") + "\n" + e.Description.Trim())).ToArray())).ToArray();
        var shown = SelectInline(groups);
        var listable = groups.Sum(g => g.Entries.Length);
        var unlisted = shown.Count < listable || _catalog.Entries.Any(e => e.Tool.Deferred);
        var declared = _catalog.Entries.Where(e => e.Tool.Declared).Select(e =>
            $"`{e.Id}`" + (e.Id == e.Tool.Name ? "" : $" (direct name: `{e.Tool.Name}`)") +
            $" → `{SchemaDeclaration.Render(e.Tool.OutputSchema)}`").ToArray();
        // The limits a script may lower with @options; the example shows the host's values.
        var options = FormattableString.Invariant($"{{\"max_output_tokens\": {_options.MaxModelOutputChars / 4}, \"timeout_ms\": {Math.Max(1L, (long)_options.Runtime.Timeout.TotalMilliseconds)}}}");
        var sections = new List<string>
        {
            $$"""
            Run JavaScript that calls other tools. Pass raw JavaScript in the code string, not a Markdown code fence, run as an async function body in a djs sandbox: top-level `await` and `return` work. No Node, file system, network, or timers.
            - `await tools.<name>({ ...args })` resolves to a JSON-compatible value and rejects with an Error on failure. Calls still running when the script ends receive cancellation.
            - Optional first line, only to lower these limits: `// @options: {{options}}`
            - Use codemode to batch independent tool calls (Promise.allSettled), chain them, or filter large output, instead of many separate calls.
            """,
            "Globals:\n- `text(value)`, `console.log(...)`, and top-level `return` add output; `exit()` ends the script. With several text items, each starts with a `==> text N/M <==` line, and `console` lines follow the other output in one `<console_output>` block."
            + (_options.EnableImages ? "\n- `image(dataUrlOrImageBlock)` adds an inline image. Use base64 data URLs or image blocks; remote URLs are not supported." : "")
            + (persistentStore ? "\n- `store(key, value)` and `load(key)` keep JSON values across codemode calls." : "\n- `store(key, value)` and `load(key)` keep JSON values during this script.")
            + (unlisted ? "\n- `ALL_TOOLS`, `await searchTools(query, { limit?, namespace? })`, `await describeTool(name)`, `await describeNamespace(name)`: find unlisted tools, such as MCP tools." : "")
        };
        if (_options.CompactInstructions)
        {
            sections[0] = "Run raw JavaScript in the code string, not a Markdown code fence. Async function body in djs; top-level await/return. No Node, filesystem, network or timers.\n" +
                "Call await tools.<name>({args}) for JSON-compatible results; failures reject. Unfinished calls receive cancellation on script end. Batch (Promise.allSettled), chain or filter calls.\n" +
                "Optional first line (lower limits only): // @options: " + options;
            sections[1] = "Globals: text(value), console.log(...), return value (output); exit() (stop). " +
                (persistentStore ? "store(key,value)/load(key) persist JSON between calls." : "store(key,value)/load(key) keep JSON during this script.") +
                (_options.EnableImages ? " image(dataUrlOrImageBlock) emits an image; no remote URLs." : "") +
                (unlisted ? "\nALL_TOOLS, await searchTools(query,{limit?,namespace?}), await describeTool(name), await describeNamespace(name) find unlisted tools." : "");
        }
        if (unlisted && _options.CompactDiscovery)
            sections.Add("Discovery lists contain short descriptions. Use describeTool(name) for complete argument and return declarations. Search narrowly; do not print the entire catalogue.");
        if (declared.Length > 0)
            sections.Add("Declared tools that scripts can also call, with the same arguments; arrows show resolved return types: " + string.Join(", ", declared) + ".");
        if (groups.Length == 0) return string.Join("\n\n", sections);
        var catalogue = new List<string> { "Script-only tools (call them inside a codemode script as `tools.<name>(args)`, not as direct tool calls):" };
        foreach (var group in groups)
        {
            var visible = group.Entries.Where(e => shown.Contains(e.Entry.Id)).ToArray();
            if (group.Name.Length > 0)
            {
                var listing = visible.Length == group.Entries.Length ? "" : visible.Length == 0
                    ? " (tools not listed)" : " (some tools not listed)";
                var summary = group.Entries[0].Entry.Tool.NamespaceDescription?.Trim();
                catalogue.Add("## " + group.Name + listing + (string.IsNullOrEmpty(summary) ? "" : "\n" + summary));
            }
            else if (visible.Length < group.Entries.Length)
                catalogue.Add("(some tools not listed)");
            if (_options.CompactDeclarations && visible.Length > 0)
                catalogue.Add("```ts\ndeclare const tools: {\n" + string.Join("\n", visible.Select(e => e.Section)) + "\n};\n```");
            else
                catalogue.AddRange(visible.Select(e => e.Section));
        }
        sections.Add(string.Join("\n\n", catalogue));
        return string.Join("\n\n", sections);
    }

    /// <summary>Round-robin across groups, shortest sections first, within the inline token budget.</summary>
    private HashSet<string> SelectInline((string Name, (CodeModeCatalog.Entry Entry, string Section)[] Entries)[] groups)
    {
        var queues = groups.Select(g => new Queue<(CodeModeCatalog.Entry Entry, string Section)>(
            g.Entries.OrderBy(e => e.Section.Length))).ToArray();
        var remaining = _options.InlineBudget;
        var shown = new HashSet<string>(StringComparer.Ordinal);
        var active = true;
        while (active)
        {
            active = false;
            foreach (var queue in queues)
            {
                if (!queue.TryPeek(out var item)) continue;
                var cost = (item.Section.Length + 3) / 4;
                if (cost > remaining) { queue.Clear(); continue; }
                queue.Dequeue();
                remaining -= cost;
                shown.Add(item.Entry.Id);
                active = true;
            }
        }
        return shown;
    }

    public async Task<CodeModeResult> ExecuteAsync(string code, CodeModeToolDispatcher dispatcher,
        IReadOnlyDictionary<string, JsonElement>? store = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(code);
        cancellationToken.ThrowIfCancellationRequested();
        using var operation = CodeModeDiagnostics.Begin(CodeModeDiagnostics.Kind.Script);
        var watch = Stopwatch.StartNew();
        var state = new ExecutionState(_options, store);
        if (CodeModeDiagnostics.SourceBytes.Enabled)
            CodeModeDiagnostics.SourceBytes.Record(Encoding.UTF8.GetByteCount(code));
        CodeModeDiagnostics.CatalogueSize.Record(_catalog.Entries.Count);
        var calls = new ConcurrentQueue<CallTrace>();
        var outputChars = _options.MaxModelOutputChars;
        try
        {
            var source = CodeModeSource.Parse(code, _options);
            outputChars = source.ModelOutputChars;
            if (Encoding.UTF8.GetByteCount(source.Code) > source.Runtime.MaxSourceBytes)
                throw new DjsException(DjsErrorKind.Limit, "Script exceeds the source limit.");
            var data = JsonSerializer.Serialize(new { catalogue = _catalogueData, code = source.Code, images = _options.EnableImages });
            await _runtime.ExecuteCoreAsync(Prelude, Dispatch, state.Control,
                source.Runtime, cancellationToken, data).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.Completed)
                throw new DjsException(DjsErrorKind.Script, "Script terminated without a valid completion.");
            operation.Success();
            return new(true, state.Value, state.Output.ToArray(), state.Writes(), null, watch.Elapsed, outputChars, SnapshotCalls());
        }
        catch (DjsException) when (cancellationToken.IsCancellationRequested)
        {
            operation.Fail("cancelled");
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (DjsException e)
        {
            operation.Fail(CodeModeDiagnostics.Outcome(e.Kind));
            return new(false, null, state.Output.ToArray(), EmptyWrites(), new(e.Kind, e.Message),
                watch.Elapsed, outputChars, SnapshotCalls());
        }
        catch (JsonException) when (cancellationToken.IsCancellationRequested)
        {
            operation.Fail("cancelled");
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (JsonException)
        {
            operation.Fail("script_error");
            return new(false, null, state.Output.ToArray(), EmptyWrites(),
                new(DjsErrorKind.Script, "Invalid JSON bridge message."), watch.Elapsed, outputChars, SnapshotCalls());
        }

        catch (OperationCanceledException)
        {
            operation.Fail("cancelled");
            throw;
        }
        finally
        {
            CodeModeDiagnostics.OutputChars.Record(state.OutputSize);
            CodeModeDiagnostics.OutputItems.Record(state.Output.Count + (state.Value is null ? 0 : 1));
            operation.Tag("codemode.script.output.size", state.OutputSize);
        }

        CodeModeCall[] SnapshotCalls() => calls.Select(c => new CodeModeCall(c.Name, c.Status == "running" ? "cancelled" : c.Status)).ToArray();

        async ValueTask<JsonElement> Dispatch(string name, JsonElement args, CancellationToken ct)
        {
            switch (name)
            {
                case "tool":
                    RequireArray(args, 2);
                    var toolName = RequireString(args[0]);
                    var entry = _catalog.Find(toolName)
                        ?? throw new DjsHostException("Unknown or unavailable tool: " + toolName);
                    ct.ThrowIfCancellationRequested();
                    var trace = new CallTrace(entry.Id);
                    calls.Enqueue(trace);
                    using (var toolOperation = CodeModeDiagnostics.Begin(CodeModeDiagnostics.Kind.Tool))
                    {
                        // Only a resolved, authorized catalogue name appears in spans, never in metric labels.
                        toolOperation.Tag("codemode.tool.name", entry.Tool.Name);
                        try
                        {
                            ct.ThrowIfCancellationRequested();
                            var value = await dispatcher(entry.Tool, args[1], ct).ConfigureAwait(false);
                            trace.Status = "ok";
                            toolOperation.Success();
                            return value;
                        }
                        catch (OperationCanceledException) { trace.Status = "cancelled"; toolOperation.Fail("cancelled"); throw; }
                        catch { trace.Status = "error"; throw; }
                    }
                case "searchTools":
                    RequireArray(args, 2);
                    var query = RequireString(args[0]);
                    if (query.Length > 2048) throw new DjsHostException("Search query is too long.");
                    var limit = 8;
                    string? ns = null;
                    if (args[1].ValueKind != JsonValueKind.Null)
                    {
                        if (args[1].ValueKind != JsonValueKind.Object) throw new DjsHostException("Invalid search options.");
                        if (args[1].TryGetProperty("limit", out var l))
                        {
                            if (l.ValueKind != JsonValueKind.Number || !l.TryGetInt32(out limit) || limit <= 0)
                                throw new DjsHostException("searchTools() limit must be a positive integer.");
                            limit = Math.Min(limit, 100);
                        }
                        if (args[1].TryGetProperty("namespace", out var n) && n.ValueKind != JsonValueKind.Null)
                            ns = RequireString(n);
                    }
                    return JsonSerializer.SerializeToElement(_catalog.Search(query, limit, ns, _options.CompactDiscovery));
                case "describeTool":
                    return JsonSerializer.SerializeToElement(_catalog.Find(RequireString(args))?.Description);
                case "describeNamespace":
                    return JsonSerializer.SerializeToElement(_catalog.NamespaceDescription(RequireString(args)));
                default: throw new DjsHostException("Unknown host capability.");
            }
        }
    }

    private const string Prelude = """
            const __input = JSON.parse(__data);
            const __catalogue = __input.catalogue;
            const tools = Object.create(null);
            for (const entry of __catalogue) {
                const invoke = (args) => callHost("tool", [entry.name, args]);
                tools[entry.name] = invoke;
                tools[entry.id] = invoke;
            }
            Object.freeze(tools);
            const ALL_TOOLS = Object.freeze(__catalogue.map(e => Object.freeze({ name: e.id, description: e.description })));
            const searchTools = (query, options) => callHost("searchTools", [query, options]);
            const describeTool = async (name) => (await callHost("describeTool", name)) ?? undefined;
            const describeNamespace = async (name) => (await callHost("describeNamespace", name)) ?? undefined;
            const __format = (value) => value === null || (typeof value !== "object" && typeof value !== "function")
                ? String(value) : (JSON.stringify(value) ?? String(value));
            const __consoleFormat = (value) => {
                if (value instanceof Error) return String(value);
                try { return __format(value); } catch (_) { return String(value); }
            };
            const text = (value) => { signalHost("text", __format(value)); };
            const image = (value) => { signalHost("image", value); };
            const __log = (...args) => { signalHost("console", args.map(__consoleFormat).join(" ")); };
            const console = Object.freeze({ log: __log, info: __log, warn: __log, error: __log, debug: __log });
            const store = (key, value) => {
                if (typeof key !== "string") throw new TypeError("store() expects a string key");
                if (value !== undefined && JSON.stringify(value) === undefined)
                    throw new TypeError("store() value is not JSON-serializable");
                signalHost("store", [key, value !== undefined, value]);
            };
            const load = (key) => { const r = signalHost("load", key); return r.found ? r.value : undefined; };
            const exit = () => { signalHost("exit", null); };
            // The user script has no lexical access to the bridge or host data.
            const __AsyncFunction = Object.getPrototypeOf(async function () {}).constructor;
            const __params = ["tools", "ALL_TOOLS", "searchTools", "describeTool", "describeNamespace",
                "text", "console", "store", "load", "exit"];
            const __values = [tools, ALL_TOOLS, searchTools, describeTool, describeNamespace,
                text, console, store, load, exit];
            if (__input.images) { __params.push("image"); __values.push(image); }
            // Pi exposes read-only globals, including through globalThis and evaluated scripts.
            for (let i = 0; i < __params.length; i++)
                Object.defineProperty(globalThis, __params[i], { value: __values[i], enumerable: true });
            const __script = new __AsyncFunction(__input.code);
            const __scriptValue = await __script();
            signalHost("complete", [__scriptValue !== undefined, __scriptValue]);
            """;

    private sealed class CallTrace(string name)
    {
        public string Name { get; } = name;
        public volatile string Status = "running";
    }

    private static CodeModeStoreWrites EmptyWrites() => new(new Dictionary<string, JsonElement>(), Array.Empty<string>());

    private static void RequireArray(JsonElement value, int count)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != count)
            throw new DjsHostException("Invalid argument list.");
    }

    private static string RequireString(JsonElement value)
        => value.ValueKind == JsonValueKind.String ? value.GetString()! :
            throw new DjsHostException("Expected a string.");

    private sealed class ExecutionState
    {
        private readonly CodeModeOptions _options;
        private readonly Dictionary<string, JsonElement> _store = new(StringComparer.Ordinal);
        private readonly Dictionary<string, JsonElement> _set = new(StringComparer.Ordinal);
        private readonly HashSet<string> _delete = new(StringComparer.Ordinal);
        private int _outputChars;
        private static readonly JsonElement Null = JsonSerializer.SerializeToElement<object?>(null);
        public List<CodeModeOutput> Output { get; } = [];
        public bool Completed { get; private set; }
        public JsonElement? Value { get; private set; }
        public int OutputSize => _outputChars + _valueChars;
        private int _valueChars;

        public ExecutionState(CodeModeOptions options, IReadOnlyDictionary<string, JsonElement>? store)
        {
            _options = options;
            if (store is not null)
                foreach (var (key, value) in store)
                {
                    if (value.ValueKind == JsonValueKind.Undefined)
                        throw new ArgumentException("Session state must be JSON.");
                    _store.Add(key, value.Clone());
                }
        }

        public CodeModeStoreWrites Writes() => new(new Dictionary<string, JsonElement>(_set),
            _delete.Order(StringComparer.Ordinal).ToArray());

        public DjsControlResult Control(string name, JsonElement args)
        {
            switch (name)
            {
                case "text":
                case "console":
                    var message = RequireString(args);
                    AddOutput(message, name == "console");
                    break;
                case "image":
                    if (!_options.EnableImages) throw new DjsHostException("Image output is not enabled.");
                    var image = CodeModeImage.Parse(args, _options.MaxImageBytes);
                    AddItem(new("", Image: image), image.Data.Length);
                    break;
                case "store":
                    RequireArray(args, 3);
                    var key = StoreKey(args[0]);
                    if (args[1].ValueKind == JsonValueKind.False)
                    {
                        _store.Remove(key);
                        _set.Remove(key);
                        _delete.Add(key);
                    }
                    else if (args[1].ValueKind == JsonValueKind.True)
                    {
                        var value = args[2].Clone();
                        var size = value.GetRawText().Length;
                        if (size > _options.MaxStoreValueChars)
                            throw new DjsHostException("Store value exceeds its character limit.");
                        long total = size + key.Length;
                        foreach (var (otherKey, otherValue) in _store)
                            if (otherKey != key) total += otherKey.Length + otherValue.GetRawText().Length;
                        if (total > _options.MaxStoreTotalChars)
                            throw new DjsHostException("Store exceeds its character limit.");
                        _store[key] = value;
                        _set[key] = value;
                        _delete.Remove(key);
                    }
                    else throw new DjsHostException("Invalid store operation.");
                    break;
                case "load":
                    var found = _store.TryGetValue(StoreKey(args), out var saved);
                    return new(JsonSerializer.SerializeToElement(new { found, value = found ? saved : Null }));
                case "exit":
                    Completed = true;
                    return new(Null, Complete: true);
                case "complete":
                    RequireArray(args, 2);
                    if (args[0].ValueKind == JsonValueKind.True)
                    {
                        var value = args[1].Clone();
                        var count = value.ValueKind == JsonValueKind.String ? value.GetString()!.Length : value.GetRawText().Length;
                        if (count > _options.MaxOutputChars - _outputChars)
                            throw new DjsException(DjsErrorKind.Limit, "Output character limit exceeded.");
                        Value = value;
                        _valueChars = count;
                    }
                    else if (args[0].ValueKind != JsonValueKind.False) throw new DjsHostException("Invalid script completion.");
                    Completed = true;
                    return new(Null, Complete: true);
                default: throw new DjsHostException("Unknown control capability.");
            }
            return new(Null);
        }

        private void AddOutput(string value, bool console)
        {
            AddItem(new(value, console), value.Length);
        }

        private void AddItem(CodeModeOutput item, int size)
        {
            if (Output.Count >= _options.MaxOutputItems || size > _options.MaxOutputChars - _outputChars)
                throw new DjsException(DjsErrorKind.Limit, "Script output limit exceeded.");
            _outputChars += size;
            Output.Add(item);
        }

        private static string StoreKey(JsonElement arg)
        {
            var key = RequireString(arg);
            if (key.Length > 1024) throw new DjsHostException("Store key is too long.");
            return key;
        }
    }
}
