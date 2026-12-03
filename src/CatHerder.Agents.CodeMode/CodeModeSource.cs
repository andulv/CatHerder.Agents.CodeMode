using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;

namespace CatHerder.Agents.CodeMode;

internal sealed record CodeModeSource(string Code, DjsOptions Runtime, int ModelOutputChars)
{
    private const string Prefix = "// @options:";

    public static CodeModeSource Parse(string code, CodeModeOptions options)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new DjsException(DjsErrorKind.Script, "Empty script.");
        var lines = code.Split('\n');
        var runtime = options.Runtime;
        var outputChars = options.MaxModelOutputChars;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].TrimStart().StartsWith(Prefix, StringComparison.Ordinal)) continue;
            if (i != 0) throw new DjsException(DjsErrorKind.Script, "@options must be on the first line.");
            try
            {
                using var doc = JsonDocument.Parse(lines[i].TrimStart()[Prefix.Length..]);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out var n) || n <= 0)
                        throw new JsonException();
                    switch (p.Name)
                    {
                        case "timeout_ms":
                            runtime = runtime with { Timeout = TimeSpan.FromMilliseconds(
                                Math.Min(runtime.Timeout.TotalMilliseconds, n)) };
                            break;
                        case "max_output_tokens":
                            // Estimated tokens only: the caller/provider owns exact tokenization.
                            outputChars = (int)Math.Clamp((long)n * 4, 256, options.MaxModelOutputChars);
                            break;
                        default: throw new JsonException();
                    }
                }
            }
            catch (JsonException)
            {
                throw new DjsException(DjsErrorKind.Script, "Invalid @options. Use positive integers for timeout_ms and max_output_tokens.");
            }
            lines[i] = "";
        }
        var body = string.Join('\n', lines);
        if (string.IsNullOrWhiteSpace(body)) throw new DjsException(DjsErrorKind.Script, "Empty script.");
        return new(body, runtime, outputChars);
    }
}
