using System.Globalization;
using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;
using Microsoft.Extensions.AI;

namespace CatHerder.Agents.CodeMode;

public sealed record CodeModeOutput(string Text, bool Console = false, CodeModeImage? Image = null);
public sealed record CodeModeStoreWrites(IReadOnlyDictionary<string, JsonElement> Set, IReadOnlyList<string> Delete);
public sealed record CodeModeError(DjsErrorKind Kind, string Message);
public sealed record CodeModeCall(string Name, string Status);

public sealed record CodeModeResult(bool Ok, JsonElement? Value, IReadOnlyList<CodeModeOutput> Output,
    CodeModeStoreWrites StoreWrites, CodeModeError? Error, TimeSpan Duration, int ModelOutputChars = 40_000,
    IReadOnlyList<CodeModeCall>? Calls = null)
{
    private List<CodeModeOutput> FormatItems()
    {
        var items = Output.Where(x => !x.Console).ToList();
        if (Value is { } value)
            items.Add(new(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()));
        var count = items.Count(x => x.Image is null);
        var index = 0;
        if (count > 1)
            for (var i = 0; i < items.Count; i++)
                if (items[i].Image is null)
                    items[i] = items[i] with { Text = $"==> text {++index}/{count} <==\n" + items[i].Text };
        var console = Output.Where(x => x.Console).Select(x => x.Text).ToArray();
        if (console.Length > 0)
            items.Add(new("<console_output>\n" + string.Join("\n", console) + "\n</console_output>"));
        if (Error is not null)
        {
            var prefix = Error.Kind == DjsErrorKind.Timeout ? "Script timed out: " :
                Error.Kind == DjsErrorKind.Script ? "" : "Script sandbox failed: ";
            var summary = Calls is { Count: > 0 }
                ? "Tool calls made before the failure (they are not undone): " +
                    string.Join(", ", Calls.Select(c => $"{c.Name} ({c.Status})"))
                : "No tool calls were made.";
            items.Add(new("Script error:\n" + prefix + Error.Message + "\n\n" + summary));
        }
        var header = (Ok ? "Script completed" : "Script failed") + "\nWall time " +
            Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " seconds\nOutput:";
        items.Insert(0, new(header));
        return items;
    }

    /// <summary>Text-only transport. Images are represented by labels, never base64 text.</summary>
    public string FormatForModel(int? maxOutputChars = null)
        => Truncate(string.Join("\n", FormatItems().Select(x => x.Image is null ? x.Text :
            $"[Image ({x.Image.MimeType}) omitted from text-only transport]")), maxOutputChars ?? ModelOutputChars);

    /// <summary>Use with providers supporting multimodal function output, for example Responses API.</summary>
    public IReadOnlyList<AIContent> FormatContentForModel()
    {
        var items = FormatItems();
        // Keep the shared text budget. Image bytes were already charged to the sandbox output limit.
        var length = items.Where(x => x.Image is null).Sum(x => (long)x.Text.Length + 1);
        if (length > ModelOutputChars)
        {
            var result = new List<AIContent> { new TextContent(Truncate(
                string.Join("\n", items.Where(x => x.Image is null).Select(x => x.Text)), ModelOutputChars)) };
            result.AddRange(items.Where(x => x.Image is not null).Select(x => (AIContent)new DataContent(
                Convert.FromBase64String(x.Image!.Data), x.Image.MimeType)));
            return result;
        }
        return items.Select(x => x.Image is null ? (AIContent)new TextContent(x.Text) :
            new DataContent(Convert.FromBase64String(x.Image.Data), x.Image.MimeType)).ToArray();
    }

    private static string Truncate(string result, int maxChars)
    {
        if (maxChars < 256) throw new ArgumentOutOfRangeException(nameof(maxChars));
        if (result.Length <= maxChars) return result;
        CodeModeDiagnostics.OutputTruncated.Add(1);
        const string marker = "\n... [output truncated] ...\n";
        var head = (maxChars - marker.Length) / 2;
        return result[..head] + marker + result[^(maxChars - head - marker.Length)..];
    }
}
