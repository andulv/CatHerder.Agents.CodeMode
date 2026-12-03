using System.Text.Json;

namespace CatHerder.Agents.CodeMode;

/// <summary>Metadata from the host's authorized catalogue. Metadata alone grants no execution rights.</summary>
public sealed record CodeModeTool(string Name, string Description, JsonElement InputSchema = default,
    JsonElement OutputSchema = default, string? Namespace = null, bool Deferred = false,
    string? NamespaceDescription = null, string? NamespaceInstructions = null,
    IReadOnlyList<string>? NamespaceAliases = null, IReadOnlyList<string>? Guidelines = null);

public delegate ValueTask<JsonElement> CodeModeToolDispatcher(
    CodeModeTool tool, JsonElement arguments, CancellationToken cancellationToken);
