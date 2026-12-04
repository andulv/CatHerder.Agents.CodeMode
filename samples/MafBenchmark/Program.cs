using System.ClientModel;
using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using MafBenchmark;
using Microsoft.Extensions.AI;
using OpenAI;

if (args.Length > 0 && args[0] is "--help" or "-h")
{
    Console.WriteLine("""
        Usage: dotnet run --project samples/MafBenchmark -- [all|SCENARIO] [compare|off|off-concurrent|only|on] [--profile baseline|short|combined|compact|discovery|all] [--repeat N] [--out PATH] [--verbose] [--max-requests N]
        Use --list, --inspect (description/discovery sizes), or --self-test without credentials.
        Default: all compare, one repetition, maximum 20 model requests per run.
        Environment: OPENAI_API_KEY, OPENAI_CHAT_MODEL_NAME, OPENAI_BASE_URL (optional), DJS_WASM (optional).
        Standard OpenAI endpoint: Responses API. Other endpoints: Chat Completions.
        """);
    return 0;
}
if (args.Length == 1 && args[0] == "--list")
{
    foreach (var name in Scenarios.Names)
    {
        var scenario = Scenarios.Create(name);
        Console.WriteLine($"{name,-15} {scenario.Tools.Count,3} tools  {scenario.Description}");
    }
    return 0;
}
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };

if (args.Length == 1 && args[0] == "--inspect")
{
    using var probe = new DjsRuntime(FindWasm());
    await BenchmarkInspection.RunAsync(probe, cancellation.Token);
    return 0;
}

if (args.Length == 1 && args[0] == "--self-test")
{
    using var probe = new DjsRuntime(FindWasm());
    var ok = true;
    foreach (var name in Scenarios.Names)
    {
        var result = await BenchmarkRunner.RunReferenceAsync(name, probe, cancellation.Token);
        Console.WriteLine($"{name}: {(result.Score.Correct ? "PASS" : "FAIL")}");
        if (!result.Score.Correct)
        {
            Console.WriteLine(JsonSerializer.Serialize(result.Score));
            foreach (var output in result.Outputs) Console.WriteLine(output);
            ok = false;
        }
    }
    return ok ? 0 : 1;
}

var scenarioName = args.FirstOrDefault() ?? "all";
var modeName = args.Length > 1 ? args[1] : "compare";
if (scenarioName != "all" && !Scenarios.Names.Contains(scenarioName))
    throw new ArgumentException("Unknown scenario. Use --list.");
if (!BenchmarkModes.IsValid(modeName))
    throw new ArgumentException("Mode must be compare, off, off-concurrent, only or on.");
var profile = "baseline";
var repetitions = 1;
var maxRequests = 20;
var verbose = false;
string? outputPath = null;
for (var i = 2; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--profile" when i + 1 < args.Length:
            profile = args[++i];
            break;
        case "--repeat" when i + 1 < args.Length:
            repetitions = int.Parse(args[++i]);
            break;
        case "--max-requests" when i + 1 < args.Length:
            maxRequests = int.Parse(args[++i]);
            break;
        case "--out" when i + 1 < args.Length:
            outputPath = args[++i];
            break;
        case "--verbose": verbose = true; break;
        default: throw new ArgumentException("Unknown or incomplete argument: " + args[i]);
    }
}
if (!BenchmarkProfiles.Names.Contains(profile)) throw new ArgumentException("Unknown profile.");
if (repetitions is < 1 or > 10 || maxRequests is < 1 or > 100)
    throw new ArgumentException("repeat must be 1–10; max-requests must be 1–100.");
var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
var model = Environment.GetEnvironmentVariable("OPENAI_CHAT_MODEL_NAME");
if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(model))
    throw new InvalidOperationException("Set OPENAI_API_KEY and OPENAI_CHAT_MODEL_NAME.");
var endpoint = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
var uri = string.IsNullOrWhiteSpace(endpoint) ? null : new Uri(endpoint);
var standard = uri is null || (uri.Scheme == "https" && uri.IsDefaultPort &&
    uri.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase));
var client = uri is null ? new OpenAIClient(apiKey)
    : new OpenAIClient(new ApiKeyCredential(apiKey), new OpenAIClientOptions { Endpoint = uri });
var transport = standard ? "responses" : "chat-completions";
#pragma warning disable OPENAI001 // Responses adapter is experimental in the pinned packages.
IChatClient NewClient() => standard ? client.GetResponsesClient().AsIChatClient(model) : client.GetChatClient(model).AsIChatClient();
#pragma warning restore OPENAI001
using var runtime = BenchmarkModes.NeedsRuntime(modeName) ? new DjsRuntime(FindWasm()) : null;
var scenarios = scenarioName == "all" ? Scenarios.Names : [scenarioName];
var results = new List<BenchmarkResult>();
var started = DateTimeOffset.UtcNow;
outputPath ??= Path.Combine("artifacts", "benchmarks", $"benchmark-{started:yyyyMMdd-HHmmss-fff}.json");
Console.WriteLine($"Model: {model} | transport: {transport} | repetitions: {repetitions}");
Console.WriteLine("All tools and data are synthetic. Live model requests incur provider usage.");
try
{
    for (var r = 1; r <= repetitions; r++)
    foreach (var name in scenarios)
    {
        // Alternate order to reduce systematic warm-up/cache bias.
        foreach (var mode in BenchmarkModes.ForRun(modeName, r))
        {
            cancellation.Token.ThrowIfCancellationRequested();
            Console.WriteLine($"Running {name} / {mode} / {r}...");
            var result = await BenchmarkRunner.RunAsync(name, mode, r, runtime, NewClient(), verbose, maxRequests, cancellation.Token, profile);
            results.Add(result);
            Console.WriteLine($"{(result.Score.Correct && result.Error is null ? "PASS" : "FAIL")}  {result.Seconds:F2}s  " +
                $"requests={result.ModelRequests}  calls={result.LocalToolCalls}  peak={result.PeakConcurrency}  " +
                $"tokens={result.InputTokens?.ToString() ?? "?"}/{result.OutputTokens?.ToString() ?? "?"}  resultChars={result.ModelVisibleToolResultChars} descriptionChars={result.CodeModeDescriptionChars} direct={result.DirectModelCalls} scripts={result.ScriptModelCalls} invalidDirect={result.UnavailableDirectCallAttempts.Length}");
            if (!result.Score.Correct || result.Error is not null)
                Console.WriteLine(JsonSerializer.Serialize(new { result.Score, result.Error, result.Answers }));
            Save();
        }
    }
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    Console.WriteLine("Cancelled. Completed results are retained.");
    Save();
    return 130;
}
Save();
Console.WriteLine($"Results: {Path.GetFullPath(outputPath)}");
foreach (var group in results.GroupBy(x => x.Mode))
{
    var passed = group.Count(x => x.Score.Correct && x.Error is null);
    Console.WriteLine($"{group.Key}: {passed}/{group.Count()} correct; " +
        $"total requests={group.Sum(x=>x.ModelRequests)}; median successful seconds={Median(group.Where(x=>x.Score.Correct && x.Error is null).Select(x=>x.Seconds)):F2}");
}
return results.All(x => x.Score.Correct && x.Error is null) ? 0 : 1;

void Save()
{
    var path = Path.GetFullPath(outputPath!);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new
    {
        schemaVersion = 3, profile, model, transport, started, repetitions, maxRequests, results
    }, new JsonSerializerOptions { WriteIndented = true }));
    File.Move(path + ".tmp", path, overwrite: true);
}

static double Median(IEnumerable<double> values)
{
    var sorted = values.Order().ToArray();
    return sorted.Length == 0 ? 0 : (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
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
