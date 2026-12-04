using CatHerder.Agents.CodeMode;

namespace MafBenchmark;

// Explicit, independent experiments. None changes the library defaults.
public static class BenchmarkProfiles
{
    public static readonly string[] Names = ["baseline", "short", "combined", "compact", "discovery", "all"];
    public static CodeModeOptions Apply(CodeModeOptions options, string profile) => profile switch
    {
        "baseline" => options,
        "short" => options with { CompactInstructions = true },
        "combined" => options with { CompactDeclarations = true },
        "compact" => options with { CompactInstructions = true, CompactDeclarations = true },
        "discovery" => options with { CompactDiscovery = true },
        "all" => options with { CompactInstructions = true, CompactDeclarations = true, CompactDiscovery = true },
        _ => throw new ArgumentException("Unknown profile: " + profile)
    };
}
