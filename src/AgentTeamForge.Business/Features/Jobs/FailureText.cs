using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentTeamForge.Business.Features.Agents.Backends;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>The text of a failed agent run before ATF cuts it or sends it: without credentials.</summary>
public static partial class FailureText
{
    const string Removed = "[redacted]";

    /// <summary>Call this before a cut: a cut can remove the part that shows that a text is a credential.</summary>
    public static string Clean(string text)
    {
        // Color codes go first: one directly before a key would hide the key.
        text = GitReason.Redact(PiBackend.StripAnsi(text));
        text = Bearer().Replace(text, "$1" + Removed);
        text = NamedApiKey().Replace(text, "$1" + Removed);
        return ProviderKey().Replace(text, Removed);
    }

    /// <summary>For a text whose end a reader discarded: drops what the cut can have divided, and says that text is gone.</summary>
    public static string EndAtCut(string text)
    {
        var end = text.Length;
        while (end > 0 && !char.IsWhiteSpace(text[end - 1])) { end--; }
        var kept = text[..end].TrimEnd();
        // A password can contain a space, so an unfinished URL goes too.
        if (OpenAuthority().Match(kept) is { Success: true } url) { kept = kept[..url.Index].TrimEnd(); }
        return (kept + " [… text removed …]").TrimStart();
    }

    /// <summary>One stdout line of headless Codex: a failure event gets a clean message; every other line keeps its bytes.</summary>
    public static byte[] CleanCodexFailure(byte[] line)
    {
        if (line.AsSpan().IndexOf("\"error\""u8) < 0 && line.AsSpan().IndexOf("turn.failed"u8) < 0) { return line; }
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
            {
                return line;
            }
            var failed = type.ValueEquals("turn.failed");
            if (!failed && !type.ValueEquals("error")) { return line; }
            JsonElement message;
            var inObject = false;
            if (!failed)
            {
                if (!root.TryGetProperty("message", out message)) { return line; }
            }
            else
            {
                if (!root.TryGetProperty("error", out message)) { return line; }
                if (message.ValueKind == JsonValueKind.Object)
                {
                    inObject = true;
                    if (!message.TryGetProperty("message", out message)) { return line; }
                }
            }
            if (message.ValueKind != JsonValueKind.String) { return line; }
            var text = message.GetString()!;
            var clean = Clean(text);
            if (clean == text) { return line; }

            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                writer.WriteString("type", type.GetString());
                if (!failed) { writer.WriteString("message", clean); }
                else if (!inObject) { writer.WriteString("error", clean); }
                else
                {
                    writer.WriteStartObject("error");
                    writer.WriteString("message", clean);
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            return buffer.WrittenSpan.ToArray();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return line;
        }
    }

    // Any length, unlike GitReason. A quoted value goes to its closing quote, and the rest of the word with it. The one exception
    // is the text that Codex gives when it has no credential at all.
    [GeneratedRegex(@"(\bBearer(?!\s+or basic authentication\b)[\s:=]+)(?:tokens?\s+)?(?:""(?:\\.|[^""\\\r\n])*""?\S*|'(?:\\.|[^'\\\r\n])*'?\S*|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Bearer();

    // Without a colon or equals sign, only a quoted value is a key: the next word is ordinary text.
    [GeneratedRegex(@"(\bAPI[ _-]?key(?: provided)?(?:[ \t]*[:=][ \t]*|[ \t]+(?=[""'])))(?:""(?:\\.|[^""\\\r\n])*""?\S*|'(?:\\.|[^'\\\r\n])*'?\S*|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedApiKey();

    // OpenAI and Anthropic, Google, xAI and Groq keys.
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:sk-|AIza|xai-|gsk_)[A-Za-z0-9_-]{16,}", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderKey();

    [GeneratedRegex(@"\S*://[^/?#\r\n]*$")]
    private static partial Regex OpenAuthority();
}
