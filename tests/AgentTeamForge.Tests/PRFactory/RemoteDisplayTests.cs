using AgentTeamForge.Business.Features.Jobs;

namespace AgentTeamForge.Tests.PRFactory;

public sealed class RemoteDisplayTests
{
    [Theory]
    [InlineData("https::https://oauth2:SECRET@h/r.git", "https::https://h/r.git")]
    [InlineData("git+ssh://u:SECRET@h/r.git", "git+ssh://h/r.git")]
    [InlineData("ssh+git://u:%53%45%43%52%45%54@h/r.git", "ssh+git://h/r.git")]
    [InlineData("https://u:prefix@SECRET:tail@h/r.git", "https://h/r.git")]
    [InlineData("A1+.-://u:SECRET@h/r.git?next=ssh://u:SECRET@other/r#end", "A1+.-://h/r.git?next=ssh://other/r#end")]
    [InlineData("git@host:team/repo.git", "git@host:team/repo.git")]
    [InlineData("ssh://u:SECRET@h?email=a@b#end", "ssh://h?email=a@b#end")]
    [InlineData("ssh://u:SECRET@h#email=a@b", "ssh://h#email=a@b")]
    public void Redaction_preserves_spelling_outside_URI_userinfo(string remote, string expected)
    {
        var display = RemoteDisplay.Redact(remote);
        Assert.Equal(expected, display);
        Assert.DoesNotContain("SECRET", display);
        Assert.DoesNotContain("%53%45%43%52%45%54", display, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("from https://u:SECRET@a.test/r.git and https://u:SECRET@b.test/r.git failed", "from https://a.test/r.git and https://b.test/r.git failed")]
    [InlineData("fatal: 'https://a.test/r.git?token=SECRET': denied", "fatal: 'https://a.test/r.git': denied")]
    [InlineData("remote: ghp_SECRETSECRET0123456789 denied", "remote: *** denied")]
    [InlineData("remote: ATCTT3SECRETSECRET0123456789 denied", "remote: *** denied")]
    [InlineData("remote: abcdefghijklmnopqrstuvwxyz234567abcdefghijklmnopqrst denied", "remote: *** denied")]
    [InlineData("password=SECRET rejected", "password=*** rejected")]
    [InlineData("Authorization: Bearer SECRET rejected", "Authorization: Bearer *** rejected")]
    [InlineData("! [rejected] 0123456789012345678901234567890123456789 -> main (fetch first)", "! [rejected] 0123456789012345678901234567890123456789 -> main (fetch first)")]
    [InlineData("fatal: could not read Password for 'https://a.test': terminal prompts disabled", "fatal: could not read Password for 'https://a.test': terminal prompts disabled")]
    public void Text_redaction_removes_credentials_and_keeps_other_text(string text, string expected) =>
        Assert.Equal(expected, RemoteDisplay.RedactText(text));
}
