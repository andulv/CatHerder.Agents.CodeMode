using System.Text.Json;

namespace CatHerder.Agents.CodeMode;

/// <summary>
/// Optional in-memory session store. Create one instance per authorized agent session/branch.
/// For durable or branched state, manage snapshots and apply CodeModeStoreWrites in the host instead.
/// </summary>
public sealed class CodeModeSession
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);

    public async Task<CodeModeResult> ExecuteAsync(CodeModeSandbox sandbox, string code,
        CodeModeToolDispatcher dispatcher, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await sandbox.ExecuteAsync(code, dispatcher, _values, cancellationToken).ConfigureAwait(false);
            if (result.Ok)
            {
                foreach (var key in result.StoreWrites.Delete) _values.Remove(key);
                foreach (var (key, value) in result.StoreWrites.Set) _values[key] = value.Clone();
            }
            return result;
        }
        finally { _gate.Release(); }
    }
}
