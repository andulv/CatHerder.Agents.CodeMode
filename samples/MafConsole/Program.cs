using System.ClientModel;
using System.Diagnostics;
using CatHerder.Agents.CodeMode;
using CatHerder.Agents.CodeMode.Djs;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;

if (args.Length > 0 && args[0] is "--help" or "-h")
{
    Console.WriteLine("""
        Usage: dotnet run --project samples/MafConsole -- [off|on|only|compare] ["prompt"]
        Default: compare (off followed by only, with independent agent sessions).
        Environment: OPENAI_API_KEY, OPENAI_CHAT_MODEL_NAME, OPENAI_BASE_URL (optional), DJS_WASM (optional).
        """);
    return;
}

var mode = args.FirstOrDefault()?.ToLowerInvariant() ?? "compare";
if (mode is not ("off" or "on" or "only" or "compare"))
    throw new ArgumentException("Mode must be off, on, only or compare. Use --help.");

var prompt = args.Length > 1 ? string.Join(" ", args.Skip(1)) : """
    Call list_cities to get the candidates. Call get_weather for every city in that list.
    Select the two warmest cities with no rain, in descending temperature order.
    Report only city names and temperatures. Use the provided tools, not prior knowledge.
    """;

var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
if (string.IsNullOrWhiteSpace(apiKey))
    throw new InvalidOperationException("Set OPENAI_API_KEY before running the live sample.");
var model = Environment.GetEnvironmentVariable("OPENAI_CHAT_MODEL_NAME") ?? "gpt-5.4-mini";
var endpoint = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
var client = string.IsNullOrWhiteSpace(endpoint)
    ? new OpenAIClient(apiKey)
    : new OpenAIClient(new ApiKeyCredential(apiKey), new OpenAIClientOptions { Endpoint = new Uri(endpoint) });

IChatClient CreateProviderClient()
{
    // Current OpenAI models support tool calling on the Responses API. Compatible
    // third-party endpoints are commonly chat-completions endpoints, selected with OPENAI_BASE_URL.
#pragma warning disable OPENAI001
    return string.IsNullOrWhiteSpace(endpoint)
        ? client.GetResponsesClient().AsIChatClient(model)
        : client.GetChatClient(model).AsIChatClient();
#pragma warning restore OPENAI001
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
using var runtime = mode == "off" ? null : new DjsRuntime(FindWasm());

var modes = mode == "compare" ? new[] { CodeModeMode.Off, CodeModeMode.Only } :
    [Enum.Parse<CodeModeMode>(mode, ignoreCase: true)];

Console.WriteLine($"Model: {model}");
Console.WriteLine($"Prompt: {prompt}");
Console.WriteLine("Weather data is fictional, fixed and local. Expected: Praia 27 C, Las Palmas 23 C.");

foreach (var current in modes)
{
    Console.WriteLine($"\n=== {current} ===");
    var local = new LocalWeatherTools();
    var catalogue = new CodeModeFunctionTool[]
    {
        new(AIFunctionFactory.Create(local.ListCities, "list_cities", "List the candidate cities.")),
        new(AIFunctionFactory.Create(local.GetWeatherAsync, "get_weather", "Get fictional weather for a city from list_cities."))
    };

    // This is the only change needed to expose the same functions via CodeMode.
    // Direct invocation is suitable here because these are trusted, read-only local functions.
    // Real applications must pass their own authorized tool dispatcher.
    var tools = current == CodeModeMode.Off
        ? catalogue.Select(t => (AITool)t.Function).ToList()
        : CodeModeFunction.CreateLoadout(runtime!, catalogue,
            CodeModeFunction.InvokeDirectAsync, current, session: new CodeModeSession()).ToList();

    using var tracedClient = new TracingChatClient(CreateProviderClient());
    var agent = new ChatClientAgent(tracedClient,
        instructions: "You are a weather assistant. Use the available tools. The weather data is fictional.",
        name: "WeatherAssistant", tools: tools);
    var session = await agent.CreateSessionAsync(cancellationToken: cancellation.Token);
    var watch = Stopwatch.StartNew();
    var response = await agent.RunAsync(prompt, session, cancellationToken: cancellation.Token);
    watch.Stop();

    Console.WriteLine($"\nAnswer: {response.Text}");
    Console.WriteLine($"Model requests: {tracedClient.Requests}");
    Console.WriteLine($"Local tool calls: {local.Calls}");
    Console.WriteLine($"Input tokens: {tracedClient.InputTokens?.ToString() ?? "not reported"}");
    Console.WriteLine($"Output tokens: {tracedClient.OutputTokens?.ToString() ?? "not reported"}");
    Console.WriteLine($"Agent wall time: {watch.Elapsed.TotalSeconds:F2}s");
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
