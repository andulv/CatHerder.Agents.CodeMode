using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using MafBenchmark;
using MafProviderBenchmark;

if (args.Length == 0 || args[0] is "--help" or "-h")
{
    Console.WriteLine("""
        Usage: dotnet run --project samples/MafProviderBenchmark -- PROVIDER MODEL [all|SCENARIO] [compare|off|off-concurrent|only|on] [--profile baseline|short|combined|compact|discovery|all] [--repeat N] [--out PATH] [--verbose]
        Providers: anthropic, gemini-generate, gemini-interactions, openai-responses, openai-freeform, openai-chat
        Use --list or --self-test for credential-free checks.
        """);
    return 0;
}
if (args[0] == "--list")
{
    Console.WriteLine("Providers: " + string.Join(", ", ProviderClients.Names));
    Console.WriteLine("Scenarios: " + string.Join(", ", Scenarios.Names));
    return 0;
}
if (args[0] == "--self-test")
{
    await TransportSelfTests.RunAsync();
    using var probe = new DjsRuntime(FindWasm());
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    await ProviderLoopSelfTests.RunAsync(probe, timeout.Token);
    return 0;
}
if (args.Length < 2 || !ProviderClients.Names.Contains(args[0]))
    throw new ArgumentException("Specify a provider and model ID. Use --help.");
var provider = args[0];
var model = args[1];
var scenarioName = args.Length > 2 ? args[2] : "all";
var modeName = args.Length > 3 ? args[3] : "compare";
if (scenarioName != "all" && !Scenarios.Names.Contains(scenarioName))
    throw new ArgumentException("Unknown scenario. Use --list.");
if (!BenchmarkModes.IsValid(modeName))
    throw new ArgumentException("Mode must be compare, off, off-concurrent, only or on.");
var profile = "baseline";
var repetitions = 1;
var maxRequests = 20;
var verbose = false;
string? outputPath = null;
for (var i = 4; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--profile" when i + 1 < args.Length:
            profile = args[++i];
            break;
        case "--repeat" when i + 1 < args.Length: repetitions = int.Parse(args[++i]); break;
        case "--max-requests" when i + 1 < args.Length: maxRequests = int.Parse(args[++i]); break;
        case "--out" when i + 1 < args.Length: outputPath = args[++i]; break;
        case "--verbose": verbose = true; break;
        default: throw new ArgumentException("Unknown or incomplete option: " + args[i]);
    }
}
if (!BenchmarkProfiles.Names.Contains(profile)) throw new ArgumentException("Unknown profile.");
if (repetitions is < 1 or > 10 || maxRequests is < 1 or > 100)
    throw new ArgumentException("repeat must be 1–10; max-requests must be 1–100.");
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
using var runtime = BenchmarkModes.NeedsRuntime(modeName) ? new DjsRuntime(FindWasm()) : null;
var scenarios = scenarioName == "all" ? Scenarios.Names : [scenarioName];
var started = DateTimeOffset.UtcNow;
outputPath ??= Path.Combine("artifacts", "benchmarks", $"benchmark-{provider}-{started:yyyyMMdd-HHmmss-fff}.json");
var results = new List<BenchmarkResult>();
Console.WriteLine($"{provider} | {model} | {repetitions} repetitions. Live requests incur provider usage.");
try
{
    for (var r = 1; r <= repetitions; r++)
    foreach (var name in scenarios)
    {
        foreach (var mode in BenchmarkModes.ForRun(modeName, r))
        {
            cancellation.Token.ThrowIfCancellationRequested();
            using var connection = ProviderClients.Create(provider, model);
            var result = await BenchmarkRunner.RunAsync(name, mode, r, runtime, connection.Client,
                verbose, maxRequests, cancellation.Token, profile);
            results.Add(result);
            Console.WriteLine($"{name} / {mode} / {r}: {(result.Score.Correct && result.Error is null ? "PASS" : "FAIL")} " +
                $"{result.Seconds:F2}s requests={result.ModelRequests} calls={result.LocalToolCalls} peak={result.PeakConcurrency} " +
                $"tokens={result.InputTokens?.ToString() ?? "?"}/{result.OutputTokens?.ToString() ?? "?"} resultChars={result.ModelVisibleToolResultChars} descriptionChars={result.CodeModeDescriptionChars} direct={result.DirectModelCalls} scripts={result.ScriptModelCalls} invalidDirect={result.UnavailableDirectCallAttempts.Length}");
            if (!result.Score.Correct || result.Error is not null)
                Console.WriteLine(JsonSerializer.Serialize(new { result.Score, result.Error, result.Answers }));
            Save();
        }
    }
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    Save();
    return 130;
}
Save();
Console.WriteLine($"Results: {Path.GetFullPath(outputPath)}");
return results.All(x => x.Score.Correct && x.Error is null) ? 0 : 1;

void Save()
{
    var path = Path.GetFullPath(outputPath!);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new
    {
        schemaVersion = 3, profile, model, transport = provider, started, repetitions, maxRequests, results,
        providerVersions = new { anthropic = "12.53.0", googleGenAI = "2.2.0", geminiInteractions = "b20fd343444e8203aec5e2df2e91132a947609e9" }
    }, new JsonSerializerOptions { WriteIndented = true }));
    File.Move(path + ".tmp", path, overwrite: true);
}

static string FindWasm()
{
    var configured = Environment.GetEnvironmentVariable("DJS_WASM");
    if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
    {
        var path = Path.Combine(dir.FullName, "artifacts", "djs", "djs.wasm");
        if (File.Exists(path)) return path;
    }
    throw new FileNotFoundException("Run bash scripts/fetch-djs.sh or set DJS_WASM.");
}
