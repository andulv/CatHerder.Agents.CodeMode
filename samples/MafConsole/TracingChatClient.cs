using System.Text.Json;
using Microsoft.Extensions.AI;

// Trace the provider-facing requests, not the individual CodeMode host calls.
internal sealed class TracingChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    public int Requests { get; private set; }
    public long? InputTokens { get; private set; } = 0;
    public long? OutputTokens { get; private set; } = 0;

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var request = ++Requests;
        Console.WriteLine($"\n[model #{request}] Request");
        foreach (var result in messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
            Console.WriteLine($"[model #{request}] Tool result: {result.Result}");
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        InputTokens += response.Usage?.InputTokenCount;
        OutputTokens += response.Usage?.OutputTokenCount;

        foreach (var call in response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
        {
            Console.WriteLine($"[model #{request}] Tool: {call.Name}");
            if (call.Name == "codemode" && call.Arguments?.TryGetValue("code", out var code) == true)
            {
                Console.WriteLine("--- JavaScript ---");
                Console.WriteLine(code is JsonElement { ValueKind: JsonValueKind.String } json ? json.GetString() : code);
                Console.WriteLine("------------------");
            }
            else
                Console.WriteLine(JsonSerializer.Serialize(call.Arguments));
        }
        return response;
    }
}
