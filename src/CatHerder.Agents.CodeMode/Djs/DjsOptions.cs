namespace CatHerder.Agents.CodeMode.Djs;

/// <summary>Limits for one guest execution. The host must also limit admission and tool operations.</summary>
public sealed record DjsOptions
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
    public int HeapBytes { get; init; } = 16 * 1024 * 1024;
    public int WasmMemoryBytes { get; init; } = 64 * 1024 * 1024;
    public int Fuel { get; init; } = 10_000_000;
    public ulong WasmFuel { get; init; } = 2_000_000_000;
    public int MaxSourceBytes { get; init; } = 256 * 1024;
    public int MaxMessageChars { get; init; } = 1024 * 1024;
    public int MaxHostCalls { get; init; } = 100;
    public int MaxConcurrentHostCalls { get; init; } = 16;

    internal void Validate()
    {
        if (Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromHours(1) ||
            HeapBytes <= 0 || WasmMemoryBytes < HeapBytes ||
            Fuel <= 0 || WasmFuel == 0 || MaxSourceBytes <= 0 ||
            MaxMessageChars <= 0 || MaxMessageChars > 16 * 1024 * 1024 ||
            MaxHostCalls <= 0 || MaxConcurrentHostCalls <= 0)
            throw new ArgumentOutOfRangeException(nameof(DjsOptions), "Invalid execution limits.");
    }
}
