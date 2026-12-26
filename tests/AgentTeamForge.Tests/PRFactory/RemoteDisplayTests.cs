using AgentTeamForge.Business.Features.Jobs;

namespace AgentTeamForge.Tests.PRFactory;

public sealed class RemoteDisplayTests
{
    [Theory]
    [InlineData("https::https://oauth2:SECRET@h/r.git", "https::https://h/r.git")]
    [InlineData("git+ssh://u:SECRET@h/r.git", "git+ssh://h/r.git")]
    [InlineData("ssh+git://u:%53%45%43%52%45%54@h/r.git", "ssh+git://h/r.git")]
    [InlineData("https://u:prefix@SECRET:tail@h/r.git", "https://h/r.git")]
    [InlineData("A1+.-://u:SECRET@h/r.git?next=ssh://u:SECRET@other/r#end", "A1+.-://h/r.git?[redacted]")]
    [InlineData("git@host:team/repo.git", "git@host:team/repo.git")]
    [InlineData("ssh://u:SECRET@h?email=a@b#end", "ssh://[redacted]?[redacted]")]
    [InlineData("ssh://u:SECRET@h#email=a@b", "ssh://[redacted]#[redacted]")]
    [InlineData("https://u:SEC?RET@h/r.git", "https://[redacted]?[redacted]")]
    [InlineData("https://u:SEC/RET@h/r.git?t=SECRET@x", "https://[redacted]?[redacted]")]
    [InlineData("https://u:SEC/RET@h/r.git", "https://[redacted]@h/r.git")]
    [InlineData("https://h:8443/r.git?contact=a@b", "https://[redacted]?[redacted]")]
    [InlineData("ssh://[::1]:22/r.git#contact=a@b", "ssh://[redacted]#[redacted]")]
    [InlineData("https://u:12/SEC?RET@h/r.git", "https://[redacted]?[redacted]")]
    [InlineData("https://u:12/SEC?RET@h/r.git?t=a@b", "https://[redacted]?[redacted]")]
    [InlineData("https://alice:12345?tail@git.example", "https://[redacted]?[redacted]")]
    public void Redaction_preserves_spelling_outside_URI_userinfo(string remote, string expected)
    {
        var display = RemoteDisplay.Redact(remote);
        Assert.Equal(expected, display);
        Assert.DoesNotContain("SEC", display);
        Assert.DoesNotContain("RET", display);
        Assert.All((string[])["alice", "12345", "tail"], part => Assert.DoesNotContain(part, display));
        Assert.DoesNotContain("%53%45%43%52%45%54", display, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("from https://u:SECRET@a.test/r.git and https://u:SECRET@b.test/r.git failed", "from https://a.test/r.git and https://b.test/r.git failed")]
    [InlineData("fatal: 'https://a.test/r.git?token=SECRET': denied", "fatal: 'https://a.test/r.git?[redacted] denied")]
    [InlineData("remote: ghp_SECRETSECRET0123456789 denied", "remote: [redacted] denied")]
    [InlineData("remote: ATCTT3SECRETSECRET0123456789 denied", "remote: [redacted] denied")]
    [InlineData("remote: abcdefghijklmnopqrstuvwxyz234567abcdefghijklmnopqrst denied", "remote: [redacted] denied")]
    [InlineData("password=SECRET rejected", "password=[redacted] rejected")]
    [InlineData("Authorization: Bearer SECRET rejected", "Authorization: [redacted]")]
    [InlineData("pwd=SECRET rejected", "pwd=[redacted] rejected")]
    [InlineData(@"password=""SEC\"" RET"" rejected", "password=[redacted] rejected")]
    [InlineData("! [rejected] 0123456789012345678901234567890123456789 -> main (fetch first)", "! [rejected] 0123456789012345678901234567890123456789 -> main (fetch first)")]
    [InlineData("fatal: could not read Password for 'https://a.test': terminal prompts disabled", "fatal: could not read Password for 'https://a.test': terminal prompts disabled")]
    public void Text_redaction_removes_credentials_and_keeps_other_text(string text, string expected) =>
        Assert.Equal(expected, GitReason.Redact(text));

    [Theory]
    [InlineData("> Authorization: Bearer SECRET\nrefused", "> Authorization: [redacted]\nrefused")]
    [InlineData("Authorization: Basic SECRET==\r\nrefused", "Authorization: [redacted]\r\nrefused")]
    [InlineData("authorization=bearer SECRET", "authorization=[redacted]")]
    [InlineData("Proxy-Authorization: Basic SECRET", "Proxy-Authorization: [redacted]")]
    [InlineData("{\"Authorization\": \"Bearer SECRET\"}", "{\"Authorization\": [redacted]")]
    [InlineData("Authorization:\nBearer SECRET\nrefused", "Authorization:\n[redacted]\nrefused")]
    [InlineData("HTTP_AUTHORIZATION=Basic SECRET", "HTTP_AUTHORIZATION=[redacted]")]
    [InlineData("authorization failed for the bearer\nrefused", "authorization failed for the bearer\nrefused")]
    public void Output_redaction_drops_authorization_header_values(string output, string expected) =>
        Assert.Equal(expected, GitReason.Redact(output));
}
