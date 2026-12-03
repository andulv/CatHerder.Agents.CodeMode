using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MafProviderBenchmark;

// Benchmark-only transport adapter. MEAI 10.11.1 maps ordinary function tools,
// not the Responses custom-tool protocol. Translate only codemode at the HTTP
// boundary so the existing MAF invocation loop and AIFunction remain unchanged.
// One handler per fresh benchmark session. Non-streaming text results only.
internal sealed class FreeformResponsesHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private readonly HashSet<string> _customCallIds = new(StringComparer.Ordinal);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Post || request.RequestUri?.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal) != true ||
            request.Content is null) return await base.SendAsync(request, cancellationToken);
        var old = request.Content;
        var body = JsonNode.Parse(await old.ReadAsStringAsync(cancellationToken))!.AsObject();
        RewriteRequest(body);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        old.Dispose();
        var response = await base.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) return response;
        try
        {
            var original = response.Content;
            var reply = JsonNode.Parse(await original.ReadAsStringAsync(cancellationToken))!.AsObject();
            RewriteResponse(reply);
            response.Content = new StringContent(reply.ToJsonString(), Encoding.UTF8, "application/json");
            original.Dispose();
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    internal void RewriteRequest(JsonObject body)
    {
        if (body["stream"]?.GetValue<bool>() == true)
            throw new NotSupportedException("Free-form benchmark supports non-streaming requests only.");
        if (body["tools"] is JsonArray tools)
            for (var i = 0; i < tools.Count; i++)
                if (tools[i] is JsonObject tool && Kind(tool) == "function" && Read(tool, "name") == "codemode")
                {
                    var description = Read(tool, "description") ?? "";
                    description = description.Replace("Pass raw JavaScript in the code string, not a Markdown code fence",
                        "Pass raw JavaScript directly, not JSON or a Markdown code fence", StringComparison.Ordinal);
                    tools[i] = new JsonObject
                    {
                        ["type"] = "custom", ["name"] = "codemode", ["description"] = description,
                        ["format"] = new JsonObject { ["type"] = "text" }
                    };
                }
        if (body["tool_choice"] is JsonObject choice && Kind(choice) == "function" && Read(choice, "name") == "codemode")
            choice["type"] = "custom";
        if (body["input"] is not JsonArray input) return;
        foreach (var node in input.OfType<JsonObject>())
        {
            var id = Read(node, "call_id");
            if (Kind(node) == "function_call" && Read(node, "name") == "codemode")
            {
                var args = JsonNode.Parse(Read(node, "arguments") ?? throw new JsonException("Missing codemode arguments."));
                var code = args?["code"]?.GetValue<string>() ?? throw new JsonException("Missing codemode code.");
                if (id is not null) _customCallIds.Add(id);
                node["type"] = "custom_tool_call";
                node["input"] = code;
                node.Remove("arguments");
                node.Remove("status");
            }
            else if (Kind(node) == "function_call_output" && id is not null && _customCallIds.Contains(id))
            {
                node["type"] = "custom_tool_call_output";
                node.Remove("status");
            }
        }
    }

    internal void RewriteResponse(JsonObject body)
    {
        if (body["output"] is not JsonArray output) return;
        foreach (var node in output.OfType<JsonObject>())
        {
            if (Kind(node) != "custom_tool_call") continue;
            if (Read(node, "name") != "codemode")
                throw new NotSupportedException("Unexpected custom tool.");
            var id = Read(node, "call_id") ?? throw new JsonException("Missing custom call ID.");
            var code = Read(node, "input") ?? throw new JsonException("Missing custom input.");
            _customCallIds.Add(id);
            node["type"] = "function_call";
            node["arguments"] = JsonSerializer.Serialize(new { code });
            node["status"] ??= "completed";
            node.Remove("input");
        }
    }

    private static string? Kind(JsonObject o) => Read(o, "type");
    private static string? Read(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
