using System.Text.Json;

namespace CatHerder.Agents.CodeMode;

/// <summary>
/// Optional in-memory session store. Create one instance per authorized agent session/branch.
/// A host that persists the agent session can carry the values along: <see cref="Snapshot"/> after a
/// run, <see cref="Restore"/> when the session (or a successor session) is loaded.
/// </summary>
public sealed class CodeModeSession
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);

    /// <summary>The current values, keyed by name (copies; safe to serialize).</summary>
    public IReadOnlyDictionary<string, JsonElement> Snapshot()
        => _values.ToDictionary(pair => pair.Key, pair => pair.Value.Clone(), StringComparer.Ordinal);

    /// <summary>Replaces the values (copies are kept). A null snapshot clears the store.</summary>
    public void Restore(IReadOnlyDictionary<string, JsonElement>? values)
    {
        _values.Clear();
        if (values is null) return;
        foreach (var (key, value) in values)
        {
            if (value.ValueKind == JsonValueKind.Undefined)
                throw new ArgumentException("Store values must be JSON.", nameof(values));
            _values[key] = value.Clone();
        }
    }

    public async Task<CodeModeResult> ExecuteAsync(CodeModeSandbox sandbox, string code,
        CodeModeToolDispatcher dispatcher, CancellationToken cancellationToken = default)
    {
        using (var wait = CodeModeDiagnostics.Begin(CodeModeDiagnostics.Kind.SessionWait))
        {
            try
            {
                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                wait.Success();
            }
            catch (OperationCanceledException) { wait.Fail("cancelled"); throw; }
        }
        using var hold = CodeModeDiagnostics.Begin(CodeModeDiagnostics.Kind.SessionHold);
        try
        {
            var result = await sandbox.ExecuteAsync(code, dispatcher, _values, cancellationToken).ConfigureAwait(false);
            // Commit point: cancellation observed before this check discards all staged writes.
            // Once the check passes, apply the complete transaction under the session gate.
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Ok)
            {
                foreach (var key in result.StoreWrites.Delete) _values.Remove(key);
                foreach (var (key, value) in result.StoreWrites.Set) _values[key] = value.Clone();
            }
            if (result.Ok) hold.Success();
            else if (result.Error is { } error) hold.Fail(CodeModeDiagnostics.Outcome(error.Kind));
            return result;
        }
        catch (OperationCanceledException) { hold.Fail("cancelled"); throw; }
        finally
        {
            try
            {
                if (CodeModeDiagnostics.StoreChars.Enabled)
                    CodeModeDiagnostics.StoreChars.Record(_values.Sum(x => (long)x.Key.Length + x.Value.GetRawText().Length));
            }
            finally { _gate.Release(); }
        }
    }
}
