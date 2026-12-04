using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;
using Microsoft.Extensions.AI;

namespace CatHerder.Agents.CodeMode.MicrosoftAI;

public enum CodeModeExposure { Direct, CodeMode, Deferred }
public enum CodeModeMode { Off, On, Only }

/// <summary>Metadata for an AIFunction already authorized for this agent.</summary>
public sealed record CodeModeFunctionTool(AIFunction Function, string? Namespace = null,
    CodeModeExposure Exposure = CodeModeExposure.Direct,
    string? NamespaceDescription = null, string? NamespaceInstructions = null,
    IReadOnlyList<string>? NamespaceAliases = null, IReadOnlyList<string>? Guidelines = null);

/// <summary>
/// Dispatch a nested invocation through the host's normal policy pipeline.
/// Outer arguments carry invocation context; nested arguments contain the script's inputs.
/// </summary>
public delegate ValueTask<object?> CodeModeFunctionDispatcher(AIFunction function,
    AIFunctionArguments nestedArguments, AIFunctionArguments outerArguments, CancellationToken cancellationToken);

/// <summary>
/// The model-facing codemode function. Register it with any Microsoft.Extensions.AI or MAF agent.
/// Construct a catalogue for the authorized session/turn and supply an explicit dispatcher.
/// </summary>
public sealed class CodeModeFunction : AIFunction
{
    private static readonly JsonElement Input = JsonSerializer.Deserialize<JsonElement>(
        """{"type":"object","properties":{"code":{"type":"string","description":"Raw JavaScript source."}},"required":["code"],"additionalProperties":false}""");
    private static readonly JsonElement Output = JsonSerializer.Deserialize<JsonElement>("""{"type":"string"}""");
    private readonly Dictionary<string, AIFunction> _functions;
    private readonly CodeModeSandbox _sandbox;
    private readonly CodeModeFunctionDispatcher _dispatcher;
    private readonly CodeModeSession? _session;
    private readonly string _description;
    private readonly bool _enableImages;

    public CodeModeFunction(DjsRuntime runtime, IEnumerable<CodeModeFunctionTool> tools,
        CodeModeFunctionDispatcher dispatcher, CodeModeOptions? options = null, CodeModeSession? session = null)
        : this(runtime, tools, dispatcher, options, session, directToolsDeclared: false)
    {
    }

    /// <param name="directToolsDeclared">
    /// True when the host also declares the Direct-exposure tools to the model (On mode): the
    /// description then names them in one line instead of repeating their declarations.
    /// </param>
    private CodeModeFunction(DjsRuntime runtime, IEnumerable<CodeModeFunctionTool> tools,
        CodeModeFunctionDispatcher dispatcher, CodeModeOptions? options, CodeModeSession? session,
        bool directToolsDeclared)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(tools);
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _session = session;
        _enableImages = options?.EnableImages == true;
        var snapshot = tools.ToArray();
        _functions = snapshot.ToDictionary(t => t.Function.Name, t => t.Function, StringComparer.Ordinal);
        _sandbox = new CodeModeSandbox(runtime, snapshot.Select(t => new CodeModeTool(
            t.Function.Name, t.Function.Description, t.Function.JsonSchema,
            t.Function.ReturnJsonSchema ?? default, t.Namespace, t.Exposure == CodeModeExposure.Deferred,
            t.NamespaceDescription, t.NamespaceInstructions, t.NamespaceAliases, t.Guidelines)
        {
            Declared = directToolsDeclared && t.Exposure == CodeModeExposure.Direct
        }), options);
        _description = _sandbox.CreateDescription(session is not null);
    }

    public override string Name => "codemode";
    public override string Description => _description;
    public override JsonElement JsonSchema => Input;
    public override JsonElement? ReturnJsonSchema => _enableImages ? null : Output;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!arguments.TryGetValue("code", out var raw))
            return "Script failed\nScript error: Missing code argument.";
        var code = raw switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } j => j.GetString(),
            _ => null
        };
        if (code is null) return "Script failed\nScript error: code must be a string.";

        var result = _session is null
            ? await _sandbox.ExecuteAsync(code, Dispatch, cancellationToken: cancellationToken).ConfigureAwait(false)
            : await _session.ExecuteAsync(_sandbox, code, Dispatch, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return _enableImages && result.Output.Any(x => x.Image is not null)
            ? result.FormatContentForModel() : result.FormatForModel();

        async ValueTask<JsonElement> Dispatch(CodeModeTool tool, JsonElement inputs, CancellationToken ct)
        {
            var function = _functions[tool.Name];
            if (inputs.ValueKind != JsonValueKind.Object)
                throw new DjsHostException("Tool arguments must be an object.");
            var nested = new AIFunctionArguments
            {
                Services = arguments.Services,
                Context = arguments.Context is null ? null : new Dictionary<object, object?>(arguments.Context)
            };
            foreach (var input in inputs.EnumerateObject())
            {
                if (!nested.TryAdd(input.Name, input.Value.Clone()))
                    throw new DjsHostException("Duplicate tool argument.");
            }
            // The dispatcher, not CodeMode, is the authorization/approval/audit boundary.
            ct.ThrowIfCancellationRequested();
            var value = await _dispatcher(function, nested, arguments, ct).ConfigureAwait(false);
            return value switch
            {
                JsonElement element when element.ValueKind != JsonValueKind.Undefined => element.Clone(),
                JsonElement => JsonSerializer.SerializeToElement<object?>(null),
                null => JsonSerializer.SerializeToElement<object?>(null),
                _ => JsonSerializer.SerializeToElement(value, value.GetType(), function.JsonSerializerOptions)
            };
        }
    }

    /// <summary>
    /// Build the model-visible tool list. Off: direct tools only. On: direct tools plus codemode;
    /// the codemode description names the direct tools instead of repeating their declarations.
    /// Only: codemode only, and its description lists the direct tools. Deferred tools remain
    /// discoverable inside scripts, not in the description.
    /// </summary>
    public static IReadOnlyList<AITool> CreateLoadout(DjsRuntime runtime,
        IEnumerable<CodeModeFunctionTool> tools, CodeModeFunctionDispatcher dispatcher,
        CodeModeMode mode = CodeModeMode.On, CodeModeOptions? options = null, CodeModeSession? session = null)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var snapshot = tools.ToArray();
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var visible = new List<AITool>();
        if (mode != CodeModeMode.Only)
            visible.AddRange(snapshot.Where(t => t.Exposure == CodeModeExposure.Direct).Select(t => t.Function));
        if (mode != CodeModeMode.Off)
            visible.Add(new CodeModeFunction(runtime, snapshot, dispatcher, options, session,
                directToolsDeclared: mode == CodeModeMode.On));
        return visible.AsReadOnly();
    }

    /// <summary>
    /// Explicit opt-in for trusted tools that need no additional host middleware.
    /// Do not use this dispatcher if approval, authorization or auditing is normally enforced outside AIFunction.
    /// </summary>
    public static ValueTask<object?> InvokeDirectAsync(AIFunction function, AIFunctionArguments nestedArguments,
        AIFunctionArguments outerArguments, CancellationToken cancellationToken)
        => function.InvokeAsync(nestedArguments, cancellationToken);
}
