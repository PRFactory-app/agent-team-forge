using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>The failure text that the ticket shows, from a real git process to the body of POST api/worker/fail.</summary>
// Not parallel: a test replaces the error stream of the full process to read the daemon log.
[CollectionDefinition(nameof(WorkspaceFailureTests), DisableParallelization = true)]
[Collection(nameof(WorkspaceFailureTests))]
public sealed partial class WorkspaceFailureTests : IDisposable
{
    // The quote is a part of the secret; each half is examined alone, because JSON escapes the quote.
    const string Secret = "pa7Qx'ss9Zk";
    static readonly string[] SecretHalves = ["pa7Qx", "ss9Zk"];

    readonly TempStateDir _tools = new();

    public void Dispose() => _tools.Dispose();

    [Fact]
    public async Task Lead_checkout_failure_reports_the_reason_from_git()
    {
        using var h = new ChainHarness(Item());
        FailCheckout(h.Repo);

        var error = await FailureAsync(h);

        Assert.Contains("The lead workspace could not be created: git worktree add failed:", error);
        Assert.Contains("fatal: base.txt: smudge filter atf-test failed", error);
    }

    [Fact]
    public async Task Member_checkout_failure_reports_the_reason_and_the_member()
    {
        using var h = new ChainHarness(TeamItem("writer", "tester"));
        FailCheckout(h.Repo, onlyIn: "child-1");

        var error = await FailureAsync(h);

        Assert.Contains("The workspace of team member 'tester' could not be created:", error);
        Assert.Contains("fatal: base.txt: smudge filter atf-test failed", error);
        Assert.DoesNotContain("'writer'", error);
        Assert.DoesNotContain("lead workspace", error);
    }

    [Theory]
    [InlineData(false, "?token=pa7Qx'ss9Zk")]
    [InlineData(true, "?token=pa7Qx'ss9Zk")]
    [InlineData(false, "?token=pa7Qx@ss9Zk")]
    [InlineData(true, "?token=pa7Qx@ss9Zk")]
    [InlineData(false, "#token=pa7Qx@ss9Zk")]
    [InlineData(true, "#token=pa7Qx@ss9Zk")]
    public async Task Url_credential_is_not_in_the_failure_payload_or_the_log(bool mismatch, string suffix)
    {
        const string userInfo = "https://user:" + Secret + "@host/repo";
        var query = "https://host/repo" + suffix;
        using var h = new ChainHarness(Item());
        if (mismatch)
        {
            h.AddSecondary(Guid.NewGuid());
            h.Server.Item.ContextJson = h.Server.Item.ContextJson!.Replace(h.SecondaryRemote!, query, StringComparison.Ordinal);
            ChainHarness.Git(h.SecondaryRepo!, "remote", "set-url", "origin", userInfo);
        }
        else { FailCheckout(h.Repo, $"cannot read '{userInfo}': refused\ncannot read '{query}': refused\n"); }

        var console = Console.Error;
        using var daemonLog = new StringWriter();
        Console.SetError(daemonLog);
        string error;
        try { error = await FailureAsync(h); }
        finally { Console.SetError(console); }

        if (!mismatch) { Assert.Contains("fatal: base.txt: smudge filter", daemonLog.ToString()); }
        Assert.Contains((suffix.Contains('@') ? "https://[redacted]" : "https://host/repo") + suffix[0] + "[redacted]", error);
        Assert.Contains(mismatch ? "Set origin and the mapping to exactly the PRFactory clone URL" : "fatal: base.txt: smudge filter", error);
        foreach (var half in SecretHalves)
        {
            Assert.DoesNotContain(half, error);
            Assert.DoesNotContain(half, h.Server.Failures[0]);
            Assert.All(h.Logs, line => Assert.DoesNotContain(half, line));
            Assert.DoesNotContain(half, daemonLog.ToString());
        }
    }

    [Theory]
    [InlineData("?contact=a@b")]
    [InlineData("#contact=a@b")]
    [InlineData("?contact=a@b&next=/docs")]
    public async Task Remote_mismatch_with_an_at_sign_in_the_query_hides_the_location_of_both_endpoints(string suffix)
    {
        using var h = new ChainHarness(Item());
        h.AddSecondary(Guid.NewGuid());
        h.Server.Item.ContextJson = h.Server.Item.ContextJson!.Replace(h.SecondaryRemote!,
            "https://git.example:8443/team/repo" + suffix, StringComparison.Ordinal);
        ChainHarness.Git(h.SecondaryRepo!, "remote", "set-url", "origin", "https://git.example:9443/team/repo" + suffix);

        var error = await FailureAsync(h);

        Assert.Contains($"expected 'https://[redacted]{suffix[0]}[redacted]'", error);
        Assert.Contains($"actual 'https://[redacted]{suffix[0]}[redacted]'", error);
        Assert.DoesNotContain("a@b", error);
    }

    [Fact]
    public async Task Pathless_malformed_remote_hides_the_user_and_a_password_that_looks_like_a_port()
    {
        const string malformed = "https://alice:12345?tail@git.example";
        using var h = new ChainHarness(Item());
        h.AddSecondary(Guid.NewGuid());
        h.Server.Item.ContextJson = h.Server.Item.ContextJson!.Replace(h.SecondaryRemote!, malformed, StringComparison.Ordinal);
        ChainHarness.Git(h.SecondaryRepo!, "remote", "set-url", "origin", malformed + "/other");

        var error = await FailureAsync(h);

        Assert.Contains("https://[redacted]?[redacted]", error);
        foreach (var half in (string[])["alice", "12345", "tail"])
        {
            Assert.DoesNotContain(half, error);
            // The field name errorDetails of the body contains "tail".
            Assert.DoesNotContain(half, h.Server.Failures[0].Replace("errorDetails", "", StringComparison.Ordinal));
            Assert.All(h.Logs, line => Assert.DoesNotContain(half, line));
        }
    }

    [Theory]
    [InlineData("primary")]
    [InlineData("secondary")]
    public async Task Secondary_repository_failure_names_the_repository_and_the_reason(string failing)
    {
        using var h = new ChainHarness(Item());
        var secondary = Guid.NewGuid();
        h.AddSecondary(secondary);
        var primary = h.Server.Item.RepositoryId!.Value;
        FailCheckout(failing == "primary" ? h.Repo : h.SecondaryRepo!);

        var error = await FailureAsync(h);

        var (name, id, other) = failing == "primary" ? ("repo", primary, secondary) : ("secondary", secondary, primary);
        Assert.Equal(1, Count(error, $"Repository '{name}' ({id:D}): "));
        Assert.Contains("fatal: base.txt: smudge filter atf-test failed", error);
        Assert.DoesNotContain(other.ToString("D"), error);
    }

    [Fact]
    public async Task Failed_fetch_reports_the_reason_from_git()
    {
        using var h = new ChainHarness(Item()) { MappingBaseBranch = "main" };
        Directory.Delete(h.Remote, true);

        var error = await FailureAsync(h);

        Assert.Contains("git fetch failed:", error);
        Assert.Contains($"fatal: '{h.Remote}' does not appear to be a git repository", error);
        Assert.DoesNotContain("workspace retained", error);
    }

    [Fact]
    public async Task Failed_remote_query_reports_the_reason_from_git()
    {
        using var h = new ChainHarness(Item());
        Directory.Delete(h.Remote, true);

        var error = await FailureAsync(h);

        Assert.Contains("git ls-remote failed:", error);
        Assert.Contains($"fatal: '{h.Remote}' does not appear to be a git repository", error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_fetch_of_a_commit_is_not_reported_as_a_missing_commit(bool bothFail)
    {
        using var h = new ChainHarness(Item());
        string reason;
        if (bothFail)
        {
            h.Server.Item.BaseSnapshot = new("main", h.BaseSha);
            Directory.Delete(h.Remote, true);
            reason = $"fatal: '{h.Remote}' does not appear to be a git repository";
        }
        else
        {
            SkipWithoutShell();
            // The repository has the commit, but the tip of the branch does not contain it.
            ChainHarness.Git(h.Repo, "checkout", "-b", "side");
            h.Server.Item.BaseSnapshot = new("main", ChainHarness.Commit(h.Repo, "side.txt", "side"));
            reason = "fatal: unable to access the remote: the network is not available";
            JobWorktree.GitProgram.Value = Script($"case \" $* \" in *\" --refetch \"*) echo '{reason}' >&2; exit 128;; esac");
        }

        string error;
        try { error = await FailureAsync(h); }
        finally { JobWorktree.GitProgram.Value = null; }

        Assert.Contains("git fetch failed:", error);
        Assert.Equal(1, Count(error, reason));
        Assert.DoesNotContain("is not on remote branch", error);
    }

    [Fact]
    public async Task Refused_login_is_reported_when_the_fetch_of_the_commit_does_not_finish()
    {
        SkipWithoutShell();
        using var h = new ChainHarness(Item());
        h.Server.Item.BaseSnapshot = new("main", h.BaseSha);
        JobWorktree.GitProgram.Value = Script($"""
            case " $* " in *" --refetch "*) exec sleep 60;; esac
            if [ "$3" = fetch ]; then echo "fatal: Authentication failed for 'https://user:{Secret}@host/repo'" >&2; exit 128; fi
            """);
        TeamWorkspace.GitTimeoutOverride.Value = TimeSpan.FromSeconds(3);

        string error;
        try { error = await FailureAsync(h); }
        finally
        {
            JobWorktree.GitProgram.Value = null;
            TeamWorkspace.GitTimeoutOverride.Value = null;
        }

        Assert.Contains("git fetch failed: fatal: Authentication failed for 'https://host/repo'", error);
        Assert.Contains($"commit {h.BaseSha}: git fetch did not finish within 3 seconds", error);
        foreach (var half in SecretHalves) { Assert.DoesNotContain(half, error); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Git_that_times_out_or_cannot_start_names_the_operation_and_the_cause(bool timesOut)
    {
        using var h = new ChainHarness(Item());
        if (timesOut)
        {
            SkipWithoutShell();
            h.MappingBaseBranch = "main";
        }
        const string notStarted = "git remote get-url could not start", late = "git fetch did not finish within 3 seconds";
        JobWorktree.GitProgram.Value = timesOut ? Script("if [ \"$3\" = fetch ]; then exec sleep 60; fi") : _tools.File("no-such-git");
        if (timesOut) { TeamWorkspace.GitTimeoutOverride.Value = TimeSpan.FromSeconds(3); }

        string error;
        try { error = await FailureAsync(h); }
        finally
        {
            JobWorktree.GitProgram.Value = null;
            TeamWorkspace.GitTimeoutOverride.Value = null;
        }

        Assert.Contains(timesOut ? late : notStarted, error);
        Assert.DoesNotContain(timesOut ? "could not start" : "did not finish", error);
    }

    [Fact]
    public async Task Long_reason_hides_a_credential_at_the_cut_and_keeps_the_final_error_line()
    {
        SkipWithoutShell();
        const int captureLimit = 1024 * 1024;
        const string fatal = "fatal: the checkout of the test repository failed";
        const string url = "https://user:" + Secret + "@host/repo";
        var inPassword = "https://user:".Length + 5;
        var text = new StringBuilder();
        void FillTo(int length)
        {
            while (length - text.Length > 160) { text.Append('x', 79).Append('\n'); }
            text.Append('x', length - text.Length - 1).Append('\n');
        }
        FillTo(600 - inPassword);
        text.Append(url).Append('\n');
        FillTo(captureLimit - inPassword);
        text.Append(url).Append('\n');
        Assert.InRange(captureLimit, text.Length - url.Length + "https://user:".Length, text.Length - "@host/repo\n".Length - 1);
        text.Append(fatal).Append('\n').Insert(text.Length, "later text ", 300).Append('\n');

        var reason = await CheckoutReasonAsync(text.ToString());

        Assert.InRange(reason.Length, 1, 2000);
        Assert.Contains(fatal, reason.Split('\n'));
        Assert.Contains(reason.Split('\n'), line => RemovedLine().IsMatch(line));
        foreach (var half in SecretHalves) { Assert.DoesNotContain(half, reason); }
    }

    [Theory]
    [InlineData(600, 1600, 1400)]
    [InlineData(600, 1900, 1400)]
    [InlineData(600, 1930, 1400)]
    [InlineData(0, 1950, 1400)]
    [InlineData(600, 1950, 0)]
    public async Task Long_final_error_line_is_complete_when_it_fits(int before, int length, int after)
    {
        SkipWithoutShell();
        const string end = "/the/path/that/failed";
        var fatal = "fatal: " + new string('e', length - "fatal: ".Length - end.Length) + end;
        static string Lines(char fill, int count) => string.Concat(Enumerable.Repeat(new string(fill, 99) + "\n", count / 100));

        var reason = await CheckoutReasonAsync(Lines('b', before) + fatal + "\n" + Lines('a', after));

        Assert.InRange(reason.Length, 1, 2000);
        Assert.Contains(fatal, reason.Split('\n'));
        Assert.Contains(reason.Split('\n'), line => RemovedLine().IsMatch(line));
    }

    [Fact]
    public async Task First_preparation_failure_never_mentions_recovery()
    {
        using var h = new ChainHarness(Item());
        FailCheckout(h.Repo);
        Assert.Null(h.Workspaces.Get(Key(h)));

        var error = await FailureAsync(h);

        Assert.Contains("could not be created", error);
        Assert.DoesNotContain("recover", error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("existing", error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("plain directory in a repository")]
    [InlineData("other branch")]
    [InlineData("detached member")]
    [InlineData("new root commit")]
    [InlineData("separate clone")]
    [InlineData("deleted directory")]
    [InlineData("removed worktree with a moved branch")]
    [InlineData("plain directory")]
    public async Task Unusable_existing_workspace_names_its_path_and_the_failed_check(string damage)
    {
        using var h = new ChainHarness(TeamItem("writer"));
        var item = h.Server.Item;
        var saved = await h.Workspaces.PrepareAsync(new WorkspaceRequest(Key(h), h.WorkspaceRoot, item.RepositoryId!.Value.ToString("D"),
            h.Repo, h.Remote, "main", $"prfactory/{item.Id}", item.ReadOnly, ["writer"]));
        var (lead, branch, sha) = (saved.LeadPath, saved.InternalBranch!, saved.StartingSha!);
        var member = saved.Members[0].Path;
        string[] expected;
        switch (damage)
        {
            case "plain directory in a repository":
                Directory.Delete(lead, true);
                Directory.CreateDirectory(lead);
                ChainHarness.Git(saved.Root, "init");
                expected = ["it is not the root of a git worktree"];
                break;
            case "other branch":
                ChainHarness.Git(lead, "checkout", "-b", "other");
                expected = [$"its branch is 'other', not '{branch}'", "HEAD is " + ChainHarness.Git(lead, "rev-parse", "HEAD")];
                break;
            case "detached member":
                ChainHarness.Git(member, "checkout", "--detach");
                expected = ["it is not on a branch", $"the expected branch is '{saved.Members[0].Branch}'",
                    "detached HEAD at " + ChainHarness.Git(member, "rev-parse", "HEAD")];
                break;
            case "new root commit":
                ChainHarness.Git(lead, "reset", "--hard", RootCommit(lead));
                expected = [$"its HEAD does not contain the starting commit {sha}"];
                break;
            case "separate clone":
                Directory.Delete(lead, true);
                ChainHarness.Git(saved.Root, "clone", h.Repo, lead);
                ChainHarness.Git(lead, "checkout", "-B", branch, sha);
                expected = ["it belongs to a different repository"];
                break;
            case "deleted directory":
                Directory.Delete(lead, true);
                expected = ["its directory is missing, but git still has it registered", "git worktree add failed:", "already registered worktree"];
                break;
            case "removed worktree with a moved branch":
                ChainHarness.Git(h.Repo, "worktree", "remove", "--force", lead);
                ChainHarness.Git(h.Repo, "update-ref", "refs/heads/" + branch, RootCommit(h.Repo));
                expected = [$"its directory is missing, and its branch '{branch}' is not at the starting commit {sha}"];
                break;
            default:
                Directory.Delete(lead, true);
                Directory.CreateDirectory(lead);
                expected = ["git rev-parse failed:", "fatal:"];
                break;
        }
        var existed = Directory.Exists(lead);

        var error = await FailureAsync(h);

        Assert.Contains(damage == "detached member" ? $"The existing workspace {member} of team member 'writer' cannot be used:"
            : $"The existing lead workspace {lead} cannot be used:", error);
        Assert.All(expected, text => Assert.Contains(text, error));
        Assert.Equal(existed, Directory.Exists(lead));
        Assert.True(Directory.Exists(member));
    }

    [Fact]
    public async Task Failure_text_hides_passwords_and_tokens_and_keeps_local_paths()
    {
        const string linux = "/home/user/work/token/file.txt", windows = @"C:\work\repo\file.txt";
        using var h = new ChainHarness(Item());
        FailCheckout(h.Repo, $"""
            cannot read https://host/repo?token={Secret}
            Authorization: Basic QXV0aFNlY3JldDAxMjM0NTY3
            PRIVATE-TOKEN: headerValue71
            password="quotedFirst82 quotedLast93"
            cannot write {linux}
            cannot write {windows}

            """);

        var error = await FailureAsync(h);

        foreach (var secret in (string[])[.. SecretHalves, "QXV0aFNlY3Jl", "dDAxMjM0NTY3", "headerValue", "Value71", "quotedFirst82", "quotedLast93"])
        {
            Assert.DoesNotContain(secret, error);
        }
        Assert.Contains("cannot write " + linux, error);
        Assert.Contains("cannot write " + windows, error);
        Assert.Contains("[redacted]", error);
        Assert.Contains("fatal: base.txt: smudge filter atf-test failed", error);
    }

    /// <summary>The reason on the ticket when git worktree add prints this text and fails.</summary>
    async Task<string> CheckoutReasonAsync(string stderr)
    {
        File.WriteAllText(_tools.File("stderr.txt"), stderr);
        using var h = new ChainHarness(Item());
        JobWorktree.GitProgram.Value = Script(
            $"if [ \"$3 $4\" = 'worktree add' ]; then cat '{_tools.File("stderr.txt")}' >&2; exit 128; fi");
        string error;
        try { error = await FailureAsync(h); }
        finally { JobWorktree.GitProgram.Value = null; }
        const string operation = "git worktree add failed: ";
        Assert.Contains(operation, error);
        return error[(error.IndexOf(operation, StringComparison.Ordinal) + operation.Length)..];
    }

    /// <summary>One tick that must fail in the preparation: one report, no job and no completion.</summary>
    static async Task<string> FailureAsync(ChainHarness h)
    {
        await h.TickAsync();
        var error = JsonElement.Parse(Assert.Single(h.Server.Failures)).GetProperty("errorMessage").GetString()!;
        Assert.StartsWith("workspace preparation failed: ", error);
        Assert.Empty(h.Store.ListJobs("prfactory", "connector", 10));
        Assert.Empty(h.Server.Completions);
        return error;
    }

    /// <summary>A required smudge filter that prints the text and fails, in every checkout or only in the named directory.</summary>
    void FailCheckout(string repo, string text = "", string? onlyIn = null)
    {
        ChainHarness.Commit(repo, ".gitattributes", "*.txt filter=atf-test\n");
        ChainHarness.Git(repo, "push", "origin", "main");
        var output = _tools.File("filter.txt");
        File.WriteAllText(output, text);
        var fail = $"cat '{output.Replace('\\', '/')}' >&2; exit 1";
        // Set after the commit: a required filter without a clean command also refuses git add.
        ChainHarness.Git(repo, "config", "filter.atf-test.smudge",
            onlyIn is null ? fail : $"case \"$PWD\" in */{onlyIn}) {fail};; *) cat;; esac");
        ChainHarness.Git(repo, "config", "filter.atf-test.required", "true");
    }

    static void SkipWithoutShell() => Assert.SkipWhen(OperatingSystem.IsWindows(), "the git stand-in is a shell script");

    /// <summary>A git program that runs the fault first and is the real git otherwise. ATF passes -C and the directory first.</summary>
    string Script(string fault)
    {
        var path = _tools.File("git");
        FakeExecutable.Write(path, $"#!/bin/sh\n{fault}\nexec git \"$@\"\n");
        return path;
    }

    static string RootCommit(string repo) => ChainHarness.Git(repo, "-c", "user.name=Test", "-c", "user.email=test@localhost",
        "commit-tree", "HEAD^{tree}", "-m", "new root");

    static int Count(string text, string part) => text.Split(part).Length - 1;

    static string Key(ChainHarness h) => $"{ChainServer.Url}|{h.Server.Item.Id:D}";

    static PRFactoryWorkItem Item() => new()
    {
        Id = Guid.NewGuid(),
        Type = "Implementation",
        RepositoryId = Guid.NewGuid(),
        LeaseToken = Guid.NewGuid(),
        AgentType = PRFactoryAgentType.Codex,
        Prompt = "Implement",
        TicketArtefactFolder = "ticket"
    };

    static PRFactoryWorkItem TeamItem(params string[] members)
    {
        var item = Item();
        item.TeamPlan = new PRFactoryTeamPlan
        {
            RecipeName = "team",
            MaxConcurrentChildren = members.Length,
            Members = [new PRFactoryTeamMember { Name = "lead", IsLead = true },
                .. members.Select((name, order) => new PRFactoryTeamMember { Name = name, Role = "Write", Order = order + 1 })]
        };
        return item;
    }

    [GeneratedRegex(@"^\[… \d+ characters removed …\]$")]
    private static partial Regex RemovedLine();
}
