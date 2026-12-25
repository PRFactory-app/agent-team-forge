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
}
