namespace MafBenchmark;

public static class BenchmarkModes
{
    public static bool IsValid(string mode) => mode is "compare" or "off" or "off-concurrent" or "only" or "on";
    public static bool NeedsRuntime(string mode) => mode is not ("off" or "off-concurrent");
    public static string[] ForRun(string mode, int repetition)
    {
        if (mode != "compare")
            return [mode switch
            {
                "off" => "Off", "off-concurrent" => "OffConcurrent", "only" => "Only", "on" => "On",
                _ => throw new ArgumentException("Unknown benchmark mode.")
            }];
        string[] modes = ["OffConcurrent", "On", "Only", "Off"];
        var offset = (repetition - 1) % modes.Length;
        return [.. modes.Skip(offset), .. modes.Take(offset)];
    }
}
