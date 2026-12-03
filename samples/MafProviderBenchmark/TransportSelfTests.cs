using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace MafProviderBenchmark;

// No network or API key. Exercise actual HTTP translation, including correlation
// IDs and raw code round trips, while leaving ordinary tools untouched.
internal static class TransportSelfTests
{
    public static async Task RunAsync()
    {
        using var http = new HttpClient(new FreeformResponsesHandler(new FakeEndpoint()));
        var first = await Post("""
            {"tools":[{"type":"function","name":"codemode","description":"Pass raw JavaScript in the code string, not a Markdown code fence","parameters":{"type":"object"},"strict":true},
              {"type":"function","name":"read","parameters":{"type":"object"}}],"input":"test"}
            """);
        var call = first["output"]![0]!;
        Check(call["type"]!.GetValue<string>() == "function_call", "Response type");
        Check(JsonNode.Parse(call["arguments"]!.GetValue<string>())!["code"]!.GetValue<string>() == "return 42;\n// raw \"quotes\"", "Code preserved");
        var second = await Post("""
            {"previous_response_id":"resp_1","input":[{"type":"function_call_output","call_id":"custom_1","output":"42"},
              {"type":"function_call_output","call_id":"normal_1","output":"ordinary"}]}
            """);
        Check(second["id"]!.GetValue<string>() == "resp_2", "Follow-up response");
        // History replay without previous_response_id.
        await Post("""
            {"input":[{"type":"function_call","call_id":"custom_1","name":"codemode","arguments":"{\"code\":\"return 42;\"}"},
              {"type":"function_call_output","call_id":"custom_1","output":"42"}]}
            """);
        Console.WriteLine("Free-form wire tests: PASS (declaration, raw source, output correlation, replay, ordinary function preservation)");

        async Task<JsonObject> Post(string json)
        {
            using var response = await http.PostAsync("https://api.openai.com/v1/responses", new StringContent(json, Encoding.UTF8, "application/json"));
            response.EnsureSuccessStatusCode();
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Transport test failed: " + message);
    }

    private sealed class FakeEndpoint : HttpMessageHandler
    {
        private int _count;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var response = ++_count switch
            {
                1 => First(body),
                2 => Second(body),
                3 => Replay(body),
                _ => throw new InvalidOperationException("Unexpected request.")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }

        private static string First(JsonNode body)
        {
            var tool = body["tools"]![0]!;
            Check(tool["type"]!.GetValue<string>() == "custom" && tool["format"]!["type"]!.GetValue<string>() == "text", "Custom declaration");
            Check(tool["parameters"] is null && tool["strict"] is null, "No function schema on custom tool");
            Check(tool["description"]!.GetValue<string>().Contains("directly, not JSON"), "Free-form prompt");
            Check(body["tools"]![1]!["type"]!.GetValue<string>() == "function", "Ordinary function unchanged");
            return """
                {"id":"resp_1","output":[{"type":"custom_tool_call","id":"ctc_1","call_id":"custom_1","name":"codemode","input":"return 42;\n// raw \"quotes\""}]}
                """;
        }

        private static string Second(JsonNode body)
        {
            Check(body["previous_response_id"]!.GetValue<string>() == "resp_1", "Server state");
            Check(body["input"]![0]!["type"]!.GetValue<string>() == "custom_tool_call_output", "Custom output");
            Check(body["input"]![0]!["output"]!.GetValue<string>() == "42", "Output value");
            Check(body["input"]![1]!["type"]!.GetValue<string>() == "function_call_output", "Ordinary output unchanged");
            return """{"id":"resp_2","output":[]}""";
        }

        private static string Replay(JsonNode body)
        {
            Check(body["input"]![0]!["type"]!.GetValue<string>() == "custom_tool_call", "Historical call type");
            Check(body["input"]![0]!["input"]!.GetValue<string>() == "return 42;", "Historical raw code");
            Check(body["input"]![1]!["type"]!.GetValue<string>() == "custom_tool_call_output", "Historical output type");
            return """{"id":"resp_3","output":[]}""";
        }
    }
}
