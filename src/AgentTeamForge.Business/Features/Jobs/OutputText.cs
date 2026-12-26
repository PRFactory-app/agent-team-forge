using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>
/// Agent output without credentials, for the job log and the agent stream. The rules are those of <see cref="FailureText"/>.
/// In a JSON document only the text values with a credential change, so its structure and all other bytes stay.
/// </summary>
public static class OutputText
{
    public const string OmittedLine = "[line omitted: could not be cleaned]";
    public const string OmittedText = "[text omitted: could not be cleaned]";

    /// <summary>One output line: the same array when nothing changes, null when the line cannot be cleaned.</summary>
    public static byte[]? CleanLine(byte[] line)
    {
        try
        {
            if (IsJson(line)) { return CleanJson(line); }
            var text = Encoding.UTF8.GetString(line);
            var clean = Clean(text);
            return clean == text ? line : Encoding.UTF8.GetBytes(clean);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>A whole result, reply or question. Call this before a division: a cut can hide a credential from the rules.</summary>
    public static string CleanText(string text)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            if (!IsJson(bytes)) { return Clean(text); }
            var clean = CleanJson(bytes);
            return clean is null ? OmittedText : ReferenceEquals(clean, bytes) ? text : Encoding.UTF8.GetString(clean);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return OmittedText;
        }
    }

    static string Clean(string text) => FailureText.Clean(text, markUserInfo: true);

    static Utf8JsonReader Reader(byte[] bytes) => new(bytes, new JsonReaderOptions { MaxDepth = int.MaxValue });

    static bool IsJson(byte[] bytes)
    {
        var reader = Reader(bytes);
        try
        {
            while (reader.Read()) { }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Replaces only the text values that change. Null when a field name holds a credential: names stay as they are.</summary>
    static byte[]? CleanJson(byte[] json)
    {
        var reader = Reader(json);
        ArrayBufferWriter<byte>? output = null;
        var copied = 0;
        var secretName = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString()!;
                if (Clean(name) != name) { return null; }
                // The rules see a name and a value together. A neutral value shows whether the name alone makes it a secret.
                var probe = name + "=\"x\"";
                secretName = Clean(probe) != probe;
                continue;
            }
            if (reader.TokenType == JsonTokenType.String)
            {
                // Throws for a lone surrogate, and then the document cannot be cleaned.
                var value = reader.GetString()!;
                var clean = secretName && value.Length > 0 ? "[redacted]" : Clean(value);
                if (clean != value)
                {
                    output ??= new ArrayBufferWriter<byte>(json.Length);
                    var start = (int)reader.TokenStartIndex;
                    output.Write(json.AsSpan(copied, start - copied));
                    output.Write("\""u8);
                    output.Write(JsonEncodedText.Encode(clean, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).EncodedUtf8Bytes);
                    output.Write("\""u8);
                    copied = (int)reader.BytesConsumed;
                }
            }
            secretName = false;
        }
        if (output is null) { return json; }
        output.Write(json.AsSpan(copied));
        return output.WrittenSpan.ToArray();
    }
}
