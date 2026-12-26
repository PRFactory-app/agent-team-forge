using System.Text;
using System.Text.Json;
using AgentTeamForge.Business.Features.Jobs;

namespace AgentTeamForge.Tests.Features.Jobs;

public sealed class OutputTextTests
{
    static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    static string? Clean(string line) => OutputText.CleanLine(Bytes(line)) is { } clean ? Encoding.UTF8.GetString(clean) : null;

    [Fact]
    public void Only_the_credential_changes_in_a_json_line()
    {
        var open = new string('[', 70);
        var close = new string(']', 70);
        string Line(string value) => "{ \"a\" : [ 12.50, \"\\u00e5\", {\"b\":[\"" + value + "\"]} ],  \"d\":1, \"d\":\"two\","
            + "\"token\":{\"v\":\"plain\"}, \"deep\":" + open + "\"x\"" + close + " }";

        var clean = Clean(Line("Bearer abc123xyz"));

        Assert.Equal(Line("Bearer [redacted]"), clean);
        using var document = JsonDocument.Parse(clean!, new JsonDocumentOptions { MaxDepth = 200 });
    }

    [Theory]
    [InlineData("""{"password":"horse"}""", """{"password":"[redacted]"}""")]
    [InlineData("""{"password":"two words","detail":"retry"}""", """{"password":"[redacted]","detail":"retry"}""")]
    [InlineData("""{"pass\u0077ord":"horse"}""", """{"pass\u0077ord":"[redacted]"}""")]
    public void Text_value_of_a_secret_name_is_removed(string line, string expected) => Assert.Equal(expected, Clean(line));

    [Theory]
    [InlineData("""{"token":123,"password":"horse"}""", """{"token":123,"password":"[redacted]"}""")]
    [InlineData("""{"token":true,"password":"horse"}""", """{"token":true,"password":"[redacted]"}""")]
    [InlineData("""{"token":false,"password":"horse"}""", """{"token":false,"password":"[redacted]"}""")]
    [InlineData("""{"token":null,"password":"horse"}""", """{"token":null,"password":"[redacted]"}""")]
    [InlineData("""{"secret":"","password":"horse"}""", """{"secret":"","password":"[redacted]"}""")]
    public void Numbers_and_booleans_of_a_secret_name_stay(string line, string expected) => Assert.Equal(expected, Clean(line));

    [Fact]
    public void Line_without_a_credential_keeps_its_bytes()
    {
        Assert.Equal("red text", Clean("\u001b[31mred\u001b[0m text"));
        byte[][] same =
        [
            Bytes("""{ "max_tokens":"5", "token_count":"7", "apiKeySource":"none", "session_id":"s-1" }"""),
            Bytes("an ordinary line about a token count\r"),
            [],
            [0x61, 0xff, 0xfe, 0x62],
        ];
        Assert.All(same, line => Assert.Equal(line, OutputText.CleanLine(line)));
    }

    [Fact]
    public void Line_with_a_credential_in_a_field_name_cannot_be_cleaned()
    {
        const string line = """{"Bearer abc123xyz":"value"}""";

        Assert.Null(OutputText.CleanLine(Bytes(line)));
        Assert.Equal(OutputText.OmittedText, OutputText.CleanText(line));
    }
}
