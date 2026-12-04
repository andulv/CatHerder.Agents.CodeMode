using CatHerder.Agents.CodeMode;
using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using Microsoft.Extensions.AI;

namespace MafBenchmark;

public static class BenchmarkInspection
{
    // No model calls. Measure the same declarations and script discovery data as live runs.
    public static async Task RunAsync(DjsRuntime runtime, CancellationToken ct)
    {
        Console.WriteLine("scenario,mode,codemode_description_chars,estimated_tokens,total_declaration_chars");
        foreach (var name in Scenarios.Names)
        foreach (var mode in new[] { "OffConcurrent", "On", "Only" })
        {
            var scenario = Scenarios.Create(name);
            var tools = mode == "OffConcurrent" ? scenario.Tools.Select(t => (AITool)t.Function).ToArray() :
                CodeModeFunction.CreateLoadout(runtime, scenario.Tools, CodeModeFunction.InvokeDirectAsync,
                    Enum.Parse<CodeModeMode>(mode), BenchmarkRunner.Options, new CodeModeSession()).ToArray();
            var chars = tools.OfType<CodeModeFunction>().Sum(t => t.Description.Length);
            var total = tools.OfType<AIFunction>().Sum(t => (long)t.Name.Length + t.Description.Length +
                (t.JsonSchema.ValueKind == JsonValueKind.Undefined ? 0 : t.JsonSchema.GetRawText().Length));
            Console.WriteLine($"{name},{mode},{chars},{(chars + 3) / 4},{total}");
        }
        Console.WriteLine("discovery,all_tools_json_chars,targeted_search_json_chars,describe_tool_chars");
        {
            var scenario = Scenarios.Create("discovery");
            var function = new CodeModeFunction(runtime, scenario.Tools, CodeModeFunction.InvokeDirectAsync,
                BenchmarkRunner.Options);
            var output = (string)(await function.InvokeAsync(new()
            {
                ["code"] = """
                    const hits = await searchTools("resolve external incident reference");
                    const full = await describeTool("incident_resolve");
                    return [JSON.stringify(ALL_TOOLS).length, JSON.stringify(hits).length, full.length];
                    """
            }, ct))!;
            const string marker = "\nOutput:\n";
            var at = output.IndexOf(marker, StringComparison.Ordinal);
            if (!output.StartsWith("Script completed", StringComparison.Ordinal) || at < 0)
                throw new InvalidOperationException(output);
            using var doc = JsonDocument.Parse(output[(at + marker.Length)..]);
            Console.WriteLine("discovery," + string.Join(",", doc.RootElement.EnumerateArray().Select(x => x.GetInt32())));
        }
    }
}
