using System.Text.Json;

namespace CatHerder.Agents.CodeMode;

/// <summary>
/// Metadata from the host's authorized catalogue. Metadata alone grants no execution rights.
/// Deferred: callable and discoverable, not listed in the description.
/// Declared: the host also declares the tool directly to the model, so the description names it
/// once instead of repeating its declaration.
/// </summary>
public sealed record CodeModeTool(string Name, string Description, JsonElement InputSchema = default,
    JsonElement OutputSchema = default, string? Namespace = null, bool Deferred = false,
    string? NamespaceDescription = null, string? NamespaceInstructions = null,
    IReadOnlyList<string>? NamespaceAliases = null, IReadOnlyList<string>? Guidelines = null)
{
    public bool Declared { get; init; }
}

public delegate ValueTask<JsonElement> CodeModeToolDispatcher(
    CodeModeTool tool, JsonElement arguments, CancellationToken cancellationToken);
