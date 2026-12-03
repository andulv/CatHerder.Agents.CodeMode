using System.Text;
using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;

namespace CatHerder.Agents.CodeMode;

public sealed record CodeModeOutput(string Text, bool Console = false);
public sealed record CodeModeStoreWrites(IReadOnlyDictionary<string, JsonElement> Set, IReadOnlyList<string> Delete);
public sealed record CodeModeError(DjsErrorKind Kind, string Message);

public sealed record CodeModeResult(bool Ok, JsonElement? Value, IReadOnlyList<CodeModeOutput> Output,
    CodeModeStoreWrites StoreWrites, CodeModeError? Error, TimeSpan Duration, int ModelOutputChars = 40_000)
{
    /// <summary>Only script-selected output is returned to the model. Nested tool results are not included.</summary>
    public string FormatForModel(int? maxOutputChars = null)
    {
        var maxChars = maxOutputChars ?? ModelOutputChars;
        if (maxChars < 256) throw new ArgumentOutOfRangeException(nameof(maxChars));
        var builder = new StringBuilder();
        builder.Append(Ok ? "Script completed" : "Script failed");
        builder.AppendLine($" ({Duration.TotalSeconds:0.000}s)");
        var text = Output.Where(x => !x.Console).Select(x => x.Text).ToList();
        if (Value is { } value)
            text.Add(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText());
        for (var i = 0; i < text.Count; i++)
        {
            if (text.Count > 1) builder.AppendLine($"==> text {i + 1}/{text.Count} <==");
            builder.AppendLine(text[i]);
        }
        var console = Output.Where(x => x.Console).ToArray();
        if (console.Length > 0)
        {
            builder.AppendLine("<console_output>");
            foreach (var item in console) builder.AppendLine(item.Text);
            builder.AppendLine("</console_output>");
        }
        if (Error is not null) builder.AppendLine("Script error: " + Error.Message);
        var result = builder.ToString().TrimEnd();
        if (result.Length <= maxChars) return result;
        const string marker = "\n... [output truncated] ...\n";
        var head = (maxChars - marker.Length) / 2;
        return result[..head] + marker + result[^(maxChars - head - marker.Length)..];
    }
}
