using System.ClientModel;
using System.ClientModel.Primitives;
using Anthropic;
using CatHerder.Agents.AI.Gemini;
using Microsoft.Extensions.AI;
using OpenAI;

namespace MafProviderBenchmark;

internal sealed record ProviderConnection(IChatClient Client, IDisposable? Transport = null) : IDisposable
{
    // BenchmarkRunner owns/disposes Client; the caller owns our optional HTTP transport.
    public void Dispose() => Transport?.Dispose();
}

internal static class ProviderClients
{
    public static readonly string[] Names =
        ["anthropic", "gemini-generate", "gemini-interactions", "openai-responses", "openai-freeform", "openai-chat"];

    public static ProviderConnection Create(string provider, string model)
    {
        switch (provider)
        {
            case "anthropic":
                Required("ANTHROPIC_API_KEY");
                return new(new AnthropicClient().AsIChatClient(model));
            case "gemini-generate":
                return new(new Google.GenAI.Client(apiKey: GoogleKey()).AsIChatClient(model));
            case "gemini-interactions":
                return new(GeminiInteractionsChatClientExtensions.CreateGeminiInteractionsChatClient(
                    GoogleKey(), model));
            case "openai-responses":
            case "openai-freeform":
            case "openai-chat":
                var key = Required("OPENAI_API_KEY");
                var endpoint = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
                var uri = string.IsNullOrWhiteSpace(endpoint) ? null : new Uri(endpoint);
                var settings = new OpenAIClientOptions();
                if (uri is not null) settings.Endpoint = uri;
                HttpClient? http = null;
                if (provider == "openai-freeform")
                {
                    if (uri is not null && (uri.Scheme != "https" || !uri.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort))
                        throw new InvalidOperationException("Free-form benchmark requires the standard OpenAI endpoint.");
                    http = new HttpClient(new FreeformResponsesHandler(new HttpClientHandler { AllowAutoRedirect = false }));
                    settings.Transport = new HttpClientPipelineTransport(http);
                }
                try
                {
                    var sdk = new OpenAIClient(new ApiKeyCredential(key), settings);
#pragma warning disable OPENAI001
                    return new(provider == "openai-chat" ? sdk.GetChatClient(model).AsIChatClient()
                        : sdk.GetResponsesClient().AsIChatClient(model), http);
#pragma warning restore OPENAI001
                }
                catch { http?.Dispose(); throw; }
            default: throw new ArgumentException("Unknown provider: " + provider);
        }
    }

    private static string GoogleKey() => Environment.GetEnvironmentVariable("GOOGLE_API_KEY") is { Length: > 0 } key
        ? key : Required("GEMINI_API_KEY");

    private static string Required(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value
        ? value : throw new InvalidOperationException("Set " + key + ".");
}
