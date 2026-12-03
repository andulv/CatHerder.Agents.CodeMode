using System.ClientModel;
using System.Text.Json;
using CatHerder.Agents.CodeMode;
using CatHerder.Agents.CodeMode.Djs;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;

const string png = "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAAF0lEQVR4nGP4z8BAEiJN9aiGUQ1DSgMAkPn/Afnh+ngAAAAASUVORK5CYII=";
var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY")
    ?? throw new InvalidOperationException("Set OPENAI_API_KEY.");
var model = Environment.GetEnvironmentVariable("OPENAI_CHAT_MODEL_NAME") ?? "gpt-6-luna";
var endpoint = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
var client = string.IsNullOrWhiteSpace(endpoint)
    ? new OpenAIClient(key)
    : new OpenAIClient(new ApiKeyCredential(key), new OpenAIClientOptions { Endpoint = new Uri(endpoint) });
#pragma warning disable OPENAI001
IChatClient provider = string.IsNullOrWhiteSpace(endpoint)
    ? client.GetResponsesClient().AsIChatClient(model)
    : client.GetChatClient(model).AsIChatClient();
#pragma warning restore OPENAI001
using var trace = new ImageTracingChatClient(provider);
using var runtime = new DjsRuntime(FindWasm());
var marker = AIFunctionFactory.Create(
    () => new { type = "image", data = png, mimeType = "image/png" },
    "read_marker_image", "Return a deterministic 16 by 16 red PNG as an image block.");
var tools = CodeModeFunction.CreateLoadout(runtime, [new(marker)],
    CodeModeFunction.InvokeDirectAsync, CodeModeMode.Only,
    options: new CodeModeOptions { EnableImages = true });
var agent = new ChatClientAgent(trace,
    instructions: "Use the codemode tool. Answer from the actual image.",
    name: "ImageSmoke", tools: tools.ToList());
var session = await agent.CreateSessionAsync();
var response = await agent.RunAsync(
    "Call read_marker_image, pass its image block to image(), then answer only: what color fills the image?");
Console.WriteLine("Model: " + model);
Console.WriteLine("Image content observed in function result: " + trace.SawImageContent);
Console.WriteLine("Image media types: " + string.Join(", ", trace.MediaTypes));
Console.WriteLine("Answer: " + response.Text);
return trace.SawImageContent ? 0 : 1;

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

sealed class ImageTracingChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public bool SawImageContent { get; private set; }
    public List<string> MediaTypes { get; } = [];

    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        foreach (var result in messages.SelectMany(x => x.Contents).OfType<FunctionResultContent>())
        {
            if (result.Result is not IEnumerable<AIContent> content) continue;
            foreach (var image in content.OfType<DataContent>())
            {
                SawImageContent = true;
                MediaTypes.Add(image.MediaType);
            }
        }
        return base.GetResponseAsync(messages, options, cancellationToken);
    }
}
