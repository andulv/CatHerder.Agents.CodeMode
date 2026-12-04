namespace CatHerder.Agents.CodeMode.Djs;

/// <summary>
/// Limits for one guest execution. The deadline stops a runaway script; fuel, the number of host
/// calls, output size and host result size are not limited. The host owns tool policy (its dispatcher).
/// </summary>
public sealed record DjsOptions
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
    public int HeapBytes { get; init; } = 16 * 1024 * 1024;
    public int WasmMemoryBytes { get; init; } = 64 * 1024 * 1024;
    public int MaxSourceBytes { get; init; } = 256 * 1024;

    internal void Validate()
    {
        if (Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromHours(1) ||
            HeapBytes <= 0 || WasmMemoryBytes < HeapBytes ||
            MaxSourceBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(DjsOptions), "Invalid execution limits.");
    }
}
