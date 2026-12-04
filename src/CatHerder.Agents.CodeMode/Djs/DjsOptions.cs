namespace CatHerder.Agents.CodeMode.Djs;

/// <summary>
/// Limits for one guest execution. Fuel, the deadline and memory bound a runaway script; the number
/// of host calls is not limited. The host owns admission and tool policy (its dispatcher).
/// </summary>
public sealed record DjsOptions
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
    public int HeapBytes { get; init; } = 16 * 1024 * 1024;
    public int WasmMemoryBytes { get; init; } = 64 * 1024 * 1024;
    public int Fuel { get; init; } = 10_000_000;
    public ulong WasmFuel { get; init; } = 2_000_000_000;
    public int MaxSourceBytes { get; init; } = 256 * 1024;
    public int MaxMessageChars { get; init; } = 1024 * 1024;

    internal void Validate()
    {
        if (Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromHours(1) ||
            HeapBytes <= 0 || WasmMemoryBytes < HeapBytes ||
            Fuel <= 0 || WasmFuel == 0 || MaxSourceBytes <= 0 ||
            MaxMessageChars <= 0 || MaxMessageChars > 16 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(DjsOptions), "Invalid execution limits.");
    }
}
