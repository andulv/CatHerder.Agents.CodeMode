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
            OutputSchema = CloneSchema(t.OutputSchema)
        }));
        _catalogueData = JsonSerializer.SerializeToElement(_catalog.Entries.Select(e =>
            new { name = e.Tool.Name, id = e.Id, description = e.Description }));
    }

    private static JsonElement CloneSchema(JsonElement schema)
        => schema.ValueKind == JsonValueKind.Undefined ? default : schema.Clone();

    public string CreateDescription(bool persistentStore = false)
    {
        var description = new StringBuilder("""
            Run JavaScript that calls other tools. Pass raw JavaScript in the code string, not a Markdown code fence.
            The script runs as an async function body: top-level await and return work.
            No Node, file system, network, or timers.
            - await tools.<name>({ ...args }) resolves to a JSON-compatible value and rejects with an Error on failure.
            - Use Promise.all or Promise.allSettled to batch independent calls, chain calls, and filter large results.
            - Only selected script output and return values reach the model.
            - Optional first line: // @options: {"max_output_tokens": 10000, "timeout_ms": 30000}

            Globals:
            - text(value), console.log(...), and top-level return add output; exit() ends the script.
            - ALL_TOOLS, await searchTools(query, { limit?, namespace? }), await describeTool(name),
              await describeNamespace(name) find unlisted tools.
            """);
        description.AppendLine();
        description.AppendLine(persistentStore
            ? "- store(key, value) and load(key) keep JSON values across codemode calls in this session."
            : "- store(key, value) and load(key) keep JSON values during this script; persistence requires a session store.");
        var remaining = (long)_options.InlineBudget * 4;
        foreach (var group in _catalog.Entries.Where(e => !e.Tool.Deferred)
                     .GroupBy(e => e.Tool.Namespace ?? "").OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var heading = group.Key.Length == 0 ? "\nNested tools:\n" : $"\nNamespace: {group.Key}\n";
            var started = false;
            foreach (var entry in group)
            {
                var section = $"\n### `{entry.Id}`\n{entry.Description}\n";
                var cost = section.Length + (started ? 0 : heading.Length);
                if (cost > remaining) continue;
                if (!started) { description.Append(heading); started = true; }
                description.Append(section);
                remaining -= cost;
            }
        }
        return description.ToString();
    }

    public async Task<CodeModeResult> ExecuteAsync(string code, CodeModeToolDispatcher dispatcher,
        IReadOnlyDictionary<string, JsonElement>? store = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(code);
        var watch = Stopwatch.StartNew();
        var state = new ExecutionState(_options, store);
        var outputChars = _options.MaxModelOutputChars;
        try
        {
            var source = CodeModeSource.Parse(code, _options);
            outputChars = source.ModelOutputChars;
            if (Encoding.UTF8.GetByteCount(source.Code) > source.Runtime.MaxSourceBytes)
                throw new DjsException(DjsErrorKind.Limit, "Script exceeds the source limit.");
            var data = JsonSerializer.Serialize(new { catalogue = _catalogueData, code = source.Code });
            await _runtime.ExecuteCoreAsync(Prelude, Dispatch, state.Control,
                source.Runtime, cancellationToken, data).ConfigureAwait(false);
            if (!state.Completed)
                throw new DjsException(DjsErrorKind.Script, "Script terminated without a valid completion.");
            return new(true, state.Value, state.Output.ToArray(), state.Writes(), null, watch.Elapsed, outputChars);
        }
        catch (DjsException e)
        {
            return new(false, null, state.Output.ToArray(), EmptyWrites(), new(e.Kind, e.Message),
                watch.Elapsed, outputChars);
        }
        catch (JsonException)
        {
            return new(false, null, state.Output.ToArray(), EmptyWrites(),
                new(DjsErrorKind.Script, "Invalid JSON bridge message."), watch.Elapsed, outputChars);
        }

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
                    return await dispatcher(entry.Tool, args[1], ct).ConfigureAwait(false);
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
                    return JsonSerializer.SerializeToElement(_catalog.Search(query, limit, ns));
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
            const __format = (value) => typeof value === "string" ? value : (JSON.stringify(value) ?? "undefined");
            const text = (value) => { signalHost("text", __format(value)); };
            const __log = (...args) => { signalHost("console", args.map(__format).join(" ")); };
            const console = Object.freeze({ log: __log, info: __log, warn: __log, error: __log, debug: __log });
            const store = (key, value) => { signalHost("store", [key, value !== undefined, value]); };
            const load = (key) => { const r = signalHost("load", key); return r.found ? r.value : undefined; };
            const exit = () => { signalHost("exit", null); };
            // The user script has no lexical access to the bridge or host data.
            const __AsyncFunction = Object.getPrototypeOf(async function () {}).constructor;
            const __script = new __AsyncFunction("tools", "ALL_TOOLS", "searchTools", "describeTool",
                "describeNamespace", "text", "console", "store", "load", "exit", __input.code);
            const __scriptValue = await __script(tools, ALL_TOOLS, searchTools, describeTool,
                describeNamespace, text, console, store, load, exit);
            signalHost("complete", [__scriptValue !== undefined, __scriptValue]);
            """;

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
            if (Output.Count >= _options.MaxOutputItems || value.Length > _options.MaxOutputChars - _outputChars)
                throw new DjsException(DjsErrorKind.Limit, "Script output limit exceeded.");
            _outputChars += value.Length;
            Output.Add(new(value, console));
        }

        private static string StoreKey(JsonElement arg)
        {
            var key = RequireString(arg);
            if (key.Length > 1024) throw new DjsHostException("Store key is too long.");
            return key;
        }
    }
}
