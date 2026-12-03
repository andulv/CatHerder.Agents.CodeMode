using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using CatHerder.Agents.AI.Gemini;
using CatHerder.Agents.CodeMode.Djs;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using MafBenchmark;
using Microsoft.Extensions.AI;
using OpenAI;

namespace MafProviderBenchmark;

// Test the actual SDKs, MAF loop and WASM runtime using an in-memory HTTP endpoint.
internal static class ProviderLoopSelfTests
{
    private const string Model = "benchmark-mock";
    private const string Key = "mock-key-not-a-credential";
    private const string CallId = "call_benchmark";

    public static async Task RunAsync(DjsRuntime runtime, CancellationToken ct)
    {
        foreach (var provider in new[] { "anthropic", "gemini-generate", "gemini-interactions", "openai-responses", "openai-freeform" })
        {
            var turn = Scenarios.Create("dependencies").Turns[0];
            var endpoint = new Endpoint(provider, turn);
            using var http = new HttpClient(provider == "openai-freeform"
                ? new FreeformResponsesHandler(endpoint) : endpoint)
            {
                BaseAddress = new Uri("https://generativelanguage.googleapis.com/v1beta/")
            };
            var result = await BenchmarkRunner.RunAsync("dependencies", CodeModeMode.Only, 1,
                runtime, Create(provider, http), false, 4, ct);
            if (endpoint.Failure is not null)
                throw new InvalidOperationException(provider + " mock endpoint failed.", endpoint.Failure);
            Check(result.Error is null && result.Score.Correct && result.ModelRequests == 2 &&
                result.LocalToolCalls == 4 && endpoint.Requests == 2,
                provider + ": " + JsonSerializer.Serialize(result));
            Console.WriteLine(provider + " MAF/CodeMode HTTP loop: PASS");
        }
    }

    private static IChatClient Create(string provider, HttpClient http) => provider switch
    {
        "anthropic" => new AnthropicClient { ApiKey = Key, HttpClient = http,
            BaseUrl = "https://api.anthropic.com" }.AsIChatClient(Model),
        "gemini-generate" => new Google.GenAI.Client(apiKey: Key,
            clientOptions: new Google.GenAI.Types.ClientOptions { HttpClientFactory = () => http }).AsIChatClient(Model),
        "gemini-interactions" => new GeminiInteractionsChatClient(http, Model),
#pragma warning disable OPENAI001
        "openai-responses" or "openai-freeform" => new OpenAIClient(new ApiKeyCredential(Key),
            new OpenAIClientOptions { Transport = new HttpClientPipelineTransport(http) })
            .GetResponsesClient().AsIChatClient(Model),
#pragma warning restore OPENAI001
        _ => throw new ArgumentException(provider)
    };

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private sealed class Endpoint(string provider, BenchmarkTurn turn) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public Exception? Failure { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try
            {
                var path = request.RequestUri!.AbsolutePath;
                Check(provider switch
                {
                    "anthropic" => path.EndsWith("/messages"),
                    "gemini-generate" => path.EndsWith(":generateContent"),
                    "gemini-interactions" => path.EndsWith("/interactions"),
                    _ => path.EndsWith("/responses")
                }, "Unexpected endpoint: " + path);
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                var current = ++Requests;
                Check(current is 1 or 2, "Unexpected model request.");
                if (current == 1)
                {
                    Check(body["tools"]!.ToJsonString().Contains("codemode"), "Missing CodeMode declaration.");
                    if (provider == "openai-freeform")
                        Check(body["tools"]![0]!["type"]!.GetValue<string>() == "custom", "Not a custom tool.");
                    if (provider == "openai-responses")
                        Check(body["tools"]![0]!["type"]!.GetValue<string>() == "function", "Not a function tool.");
                }
                else
                {
                    var wire = body.ToJsonString();
                    Check(wire.Contains("Script completed") && wire.Contains("R-96") && wire.Contains("4.8.2") &&
                        wire.Contains("approved"), "Missing real script output.");
                    if (provider != "gemini-generate")
                        Check(wire.Contains(CallId), "Missing call correlation ID.");
                    var expectedType = provider switch
                    {
                        "openai-freeform" => "custom_tool_call_output",
                        "openai-responses" => "function_call_output",
                        "gemini-interactions" => "function_result",
                        "gemini-generate" => "functionResponse",
                        _ => "tool_result"
                    };
                    Check(wire.Contains(expectedType), "Missing result type: " + expectedType);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(Reply(current)), Encoding.UTF8, "application/json")
                };
            }
            catch (Exception e) { Failure = e; throw; }
        }

        private object Reply(int current)
        {
            var first = current == 1;
            var args = new { code = turn.ReferenceScript };
            object item;
            switch (provider)
            {
                case "anthropic":
                    item = first ? (object)new { type = "tool_use", id = CallId, name = "codemode", input = args }
                        : new { type = "text", text = turn.ExpectedJson };
                    return new { id = "msg_" + current, type = "message", role = "assistant", model = Model,
                        stop_reason = first ? "tool_use" : "end_turn", stop_sequence = (string?)null, content = new[] { item },
                        usage = new { input_tokens = 10, output_tokens = 10 } };
                case "gemini-generate":
                    item = first ? (object)new { functionCall = new { name = "codemode", args, id = CallId } }
                        : new { text = turn.ExpectedJson };
                    return new { candidates = new[] { new { index = 0, finishReason = "STOP",
                        content = new { role = "model", parts = new[] { item } } } },
                        usageMetadata = new { promptTokenCount = 10, candidatesTokenCount = 10, totalTokenCount = 20 },
                        modelVersion = Model };
                case "gemini-interactions":
                    item = first ? (object)new { type = "function_call", id = CallId, name = "codemode", arguments = args }
                        : new { type = "model_output", content = new[] { new { type = "text", text = turn.ExpectedJson } } };
                    return new { id = "interaction_" + current, model = Model, status = first ? "requires_action" : "completed",
                        steps = new[] { item }, usage = new { total_input_tokens = 10, total_output_tokens = 10, total_tokens = 20 } };
                default:
                    if (first)
                        item = provider == "openai-freeform"
                            ? (object)new { type = "custom_tool_call", id = "ctc_1", call_id = CallId, name = "codemode", input = turn.ReferenceScript }
                            : new { type = "function_call", id = "fc_1", call_id = CallId, name = "codemode",
                                arguments = JsonSerializer.Serialize(args), status = "completed" };
                    else
                        item = new { type = "message", id = "msg_2", role = "assistant", status = "completed",
                            content = new[] { new { type = "output_text", text = turn.ExpectedJson, annotations = Array.Empty<object>() } } };
                    return new { id = "resp_" + current, @object = "response", created_at = 1700000000,
                        status = "completed", model = Model, output = new[] { item }, parallel_tool_calls = true,
                        tool_choice = "auto", tools = Array.Empty<object>(), temperature = 1, top_p = 1, store = true,
                        truncation = "disabled", usage = new { input_tokens = 10, output_tokens = 10, total_tokens = 20,
                            input_tokens_details = new { cached_tokens = 0 }, output_tokens_details = new { reasoning_tokens = 0 } } };
            }
        }
    }
}
