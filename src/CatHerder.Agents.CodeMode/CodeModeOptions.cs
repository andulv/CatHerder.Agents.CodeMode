using CatHerder.Agents.CodeMode.Djs;

namespace CatHerder.Agents.CodeMode;

public sealed record CodeModeOptions
{
    public DjsOptions Runtime { get; init; } = new();
    /// <summary>Opt in only when the selected chat provider supports image tool results.</summary>
    public bool EnableImages { get; init; }
    public int MaxImageBytes { get; init; } = 128 * 1024;
    /// <summary>Experimental: reduce fixed model-facing instructions. Default preserves the reference format.</summary>
    public bool CompactInstructions { get; init; }
    /// <summary>Experimental: group inline tool signatures in a single declaration per namespace.</summary>
    public bool CompactDeclarations { get; init; }
    /// <summary>Experimental: discovery lists contain short descriptions; describeTool retains the full declaration.</summary>
    public bool CompactDiscovery { get; init; }
    public int InlineBudget { get; init; } = 3000;
    public int MaxOutputChars { get; init; } = 256 * 1024;
    public int MaxOutputItems { get; init; } = 1024;
    public int MaxStoreValueChars { get; init; } = 256 * 1024;
    public int MaxStoreTotalChars { get; init; } = 1024 * 1024;
    public int MaxModelOutputChars { get; init; } = 40_000;

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Runtime);
        Runtime.Validate();
        if (MaxImageBytes <= 0 || InlineBudget < 0 || MaxOutputChars <= 0 || MaxOutputItems <= 0 ||
            MaxStoreValueChars <= 0 || MaxStoreTotalChars < MaxStoreValueChars ||
            MaxModelOutputChars < 256)
            throw new ArgumentOutOfRangeException(nameof(CodeModeOptions));
    }
}
