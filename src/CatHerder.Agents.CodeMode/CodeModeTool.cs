using System.Text.Json;

namespace CatHerder.Agents.CodeMode;

/// <summary>Tool metadata from the host's authorized catalogue. No executable capability is implied by metadata alone.</summary>
public sealed record CodeModeTool(string Name, string Description, JsonElement InputSchema = default,
    JsonElement OutputSchema = default, string? Namespace = null, bool Deferred = false);

public delegate ValueTask<JsonElement> CodeModeToolDispatcher(
    CodeModeTool tool, JsonElement arguments, CancellationToken cancellationToken);
