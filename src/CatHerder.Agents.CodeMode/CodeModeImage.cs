using System.Text.Json;
using System.Text.RegularExpressions;
using CatHerder.Agents.CodeMode.Djs;

namespace CatHerder.Agents.CodeMode;

/// <summary>Base64 data and detected media type. No remote fetch or file access.</summary>
public sealed record CodeModeImage(string Data, string MimeType)
{
    internal static CodeModeImage Parse(JsonElement value, int maxBytes)
    {
        var url = value.ValueKind == JsonValueKind.String ? value.GetString() :
            SchemaDeclaration.String(SchemaDeclaration.Get(value, "image_url"));
        if (url is null && SchemaDeclaration.String(SchemaDeclaration.Get(value, "type")) == "image")
        {
            var data = SchemaDeclaration.String(SchemaDeclaration.Get(value, "data"));
            if (!string.IsNullOrEmpty(data))
                url = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? data : "data:;base64," + data;
        }
        if (string.IsNullOrEmpty(url))
            throw new DjsHostException("image expects a base64 data URI or an image block.");
        if (url.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
            throw new DjsHostException("Remote image URLs are not supported. Pass a base64 data URI instead.");
        var comma = url.IndexOf(',');
        if (!url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || comma < 0 ||
            !url[5..comma].Split(';').Skip(1).Any(x => x.Equals("base64", StringComparison.OrdinalIgnoreCase)))
            throw new DjsHostException("Invalid image output. Pass a base64 data URI instead.");
        var encoded = Regex.Replace(url[(comma + 1)..], @"\s+", "");
        if (encoded.Length == 0 || encoded.Length % 4 != 0 || !Regex.IsMatch(encoded, @"^[A-Za-z0-9+/]+={0,2}$"))
            throw new DjsHostException("Invalid image base64.");
        if ((long)encoded.Length > ((long)maxBytes + 2) / 3 * 4)
            throw new DjsHostException("Image exceeds the byte limit.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new DjsHostException("Invalid image base64."); }
        if (bytes.Length > maxBytes) throw new DjsHostException("Image exceeds the byte limit.");
        var span = bytes.AsSpan();
        var mediaType = span.StartsWith(new byte[] {137,80,78,71,13,10,26,10}) ? "image/png" :
            span.StartsWith(new byte[] {255,216,255}) && (bytes.Length < 4 || bytes[3] != 247) ? "image/jpeg" :
            span.StartsWith("GIF87a"u8) || span.StartsWith("GIF89a"u8) ? "image/gif" :
            span.Length >= 12 && span.StartsWith("RIFF"u8) && span[8..].StartsWith("WEBP"u8) ? "image/webp" : null;
        if (mediaType is null) throw new DjsHostException("Unsupported image format. Use PNG, JPEG, GIF or WebP.");
        // Signature check, not a complete image decoder. The caller/provider must validate supported image data.
        return new(encoded, mediaType);
    }
}
