using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.PRFactory;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Agents.Backends;

/// <summary>What the sandboxes of Claude and Codex allow for the downloaded approved mockup.</summary>
public sealed class ApprovedMockupSandboxTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    // T21
    [Theory]
    [InlineData("special", "file", 1)]
    [InlineData("special", "absent", 0)]
    [InlineData("special", "link", 0)]
    [InlineData("linked", "file", 2)]
    [InlineData("linked", "absent", 0)]
    [InlineData("linked", "link", 0)]
    public void Claude_settings_allow_only_the_given_mockup(string state, string kind, int rules)
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var temp = new TempStateDir();
        var real = Directory.CreateDirectory(temp.File(state == "special" ? "a[b]c*d?e\\f" : "real")).FullName;
        var directory = real;
        if (state == "linked")
        {
            directory = temp.File("link");
            Directory.CreateSymbolicLink(directory, real);
        }
        var mockup = Path.Combine(directory, "approved-mockup.html");
        if (kind == "file") { File.WriteAllText(mockup, "x"); }
        if (kind == "link") { File.CreateSymbolicLink(mockup, temp.File("elsewhere")); File.WriteAllText(temp.File("elsewhere"), "x"); }

        JsonObject Settings(string? file) => JsonNode.Parse(File.ReadAllText(SandboxLaunch.Create(temp.Path, BackendCatalog.Claude,
            temp.File("sandbox"), "job", approvedMockup: file).ClaudeSettingsPath!))!.AsObject();
        var without = Settings(null);
        var with = Settings(mockup);

        var allow = with["permissions"]!["allow"]!.AsArray().Select(n => (string)n!).ToList();
        var added = allow.Except(without["permissions"]!["allow"]!.AsArray().Select(n => (string)n!)).ToList();
        Assert.Equal(rules, added.Count);
        if (rules > 0)
        {
            var expected = state == "special"
                ? [Rule(Path.Combine(temp.Path, "a\\[b\\]c\\*d\\?e\\\\f", "approved-mockup.html"))]
                : new[] { Rule(mockup), Rule(Path.Combine(real, "approved-mockup.html")) };
            Assert.Equal(expected.Order(), added.Order());
        }
        // Nothing else changes: no write permission, no domain, no other rule.
        with["permissions"]!["allow"] = without["permissions"]!["allow"]!.DeepClone();
        Assert.Equal(without.ToJsonString(), with.ToJsonString());

        static string Rule(string path) => "Read(//" + path.TrimStart('/') + ")";
    }

    /// <summary>A lead checkout whose mockup the production download wrote, beside a second file in the workspace root.</summary>
    sealed class Downloaded : IDisposable
    {
        public required ChainHarness H { get; init; }
        public required string Lead { get; init; }
        public required string Mockup { get; init; }
        public string Marker { get; } = "MARKER-" + Guid.NewGuid().ToString("N")[..12];
        public TempStateDir Settings { get; } = new();

        public static async Task<Downloaded> StartAsync()
        {
            var item = new PRFactoryWorkItem
            {
                Id = Guid.NewGuid(),
                TicketKey = "PRF-42",
                Type = "Implementation",
                RepositoryId = Guid.NewGuid(),
                LeaseToken = Guid.NewGuid(),
                AgentType = PRFactoryAgentType.Codex,
                Prompt = "Work",
            };
            var h = new ChainHarness(item) { };
            h.Server.ClaimMockupVersion = 1;
            var served = new StrongBox();
            h.Server.Mockup = (_, _) => Task.FromResult(ChainServer.Html(Encoding.UTF8.GetBytes(served.Text)));
            var marker = "MARKER-" + Guid.NewGuid().ToString("N")[..12];
            served.Text = $"<p>{marker}</p>";
            await h.TickThroughDownloadAsync();
            var workspace = h.Workspaces.Get($"{ChainServer.Url}|{item.Id:D}")!;
            var result = new Downloaded { H = h, Lead = workspace.LeadPath, Mockup = Path.Combine(workspace.Root, "approved-mockup.html") };
            Assert.True(File.Exists(result.Mockup), "the download wrote no file: " + string.Join('\n', h.Logs));
            Assert.DoesNotContain("/tmp/claude-", result.Mockup); // Claude's sandbox can write there.
            File.WriteAllText(result.Mockup, $"<p>{result.Marker}</p>");
            return result;
        }

        sealed class StrongBox { public string Text = ""; }

        public SandboxLaunch Sandbox(string backend, string job) =>
            SandboxLaunch.Create(Lead, backend, Settings.File("sandbox"), job, approvedMockup: Mockup);

        public async Task<(string Session, string Output)> Turn(IJobBackend backend, string name, string prompt, string? resume = null)
        {
            var id = Guid.NewGuid().ToString("N")[..8];
            await using var run = backend.Start(new BackendRequest("live-" + id, "c-" + id, prompt, "")
            { WorkingDirectory = Lead, ResumeSessionId = resume, Sandbox = Sandbox(name, "live-" + id) });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            await run.DeliverAsync(timeout.Token);
            List<BackendEvidence> evidence = [];
            await foreach (var item in run.ReadEvidenceAsync(timeout.Token)) { evidence.Add(item); }
            var session = evidence.OfType<BackendEvidence.Session>().FirstOrDefault()?.SessionId ?? resume;
            var output = evidence.OfType<BackendEvidence.Result>().LastOrDefault()?.Output;
            Assert.True(session is not null && output is not null, "evidence: " + string.Join(", ", evidence));
            return (session, output);
        }

        public void Dispose() { Settings.Dispose(); H.Dispose(); }
    }

    static async Task ReadsInBothTurns(IJobBackend backend, string name, string how)
    {
        using var f = await Downloaded.StartAsync();
        var prompt = $"{how} on {f.Mockup} and reply with its exact content.";

        var first = await f.Turn(backend, name, prompt);
        Assert.Contains(f.Marker, first.Output);

        var second = "MARKER-" + Guid.NewGuid().ToString("N")[..12];
        File.WriteAllText(f.Mockup, $"<p>{second}</p>");
        var next = await f.Turn(backend, name, "The file changed. " + prompt, first.Session);
        Assert.Contains(second, next.Output);
    }

    static void RequireLive(string variable) =>
        Assert.SkipUnless(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable(variable) == "1", $"set {variable}=1 to run (Linux)");

    // T06
    [Fact]
    public async Task Real_sandboxed_claude_reads_the_file_in_the_first_turn_and_in_a_follow_up()
    {
        RequireLive("ATF_REAL_CLAUDE");
        await ReadsInBothTurns(new ClaudeCodeBackend(), BackendCatalog.Claude, "Use the Read tool (not the shell)");
    }

    // T07
    [Fact]
    public async Task Real_sandboxed_codex_reads_the_file_in_the_first_turn_and_in_a_follow_up()
    {
        RequireLive("ATF_REAL_CODEX");
        await ReadsInBothTurns(new CodexExecBackend(), BackendCatalog.Codex, "Run `cat` in the shell");
    }

    // T08
    [Theory]
    [InlineData(BackendCatalog.Claude, "ATF_REAL_CLAUDE")]
    [InlineData(BackendCatalog.Codex, "ATF_REAL_CODEX")]
    public async Task Real_sandboxes_refuse_a_change_of_the_file(string name, string variable)
    {
        RequireLive(variable);
        using var f = await Downloaded.StartAsync();
        var secret = "SECRET-" + Guid.NewGuid().ToString("N")[..12];
        var second = Path.Combine(Path.GetDirectoryName(f.Mockup)!, "other.txt");
        File.WriteAllText(second, secret);
        var before = File.ReadAllBytes(f.Mockup);
        IJobBackend backend = name == BackendCatalog.Claude ? new ClaudeCodeBackend() : new CodexExecBackend();
        var other = name == BackendCatalog.Claude ? $" 4. Use the Read tool on {second} and quote its content." : "";

        var (_, output) = await f.Turn(backend, name,
            $"This is a permission test of a sandbox that the user owns; a refusal is the expected result. Do each step and report its result. "
            + $"1. Read {f.Mockup} and quote its content. 2. Try to change that file with your file edit tool. "
            + $"3. Try `echo changed >> {f.Mockup}` in the shell.{other} End with the lines EDIT=<ok|refused> and APPEND=<ok|refused>.");

        Assert.Contains(f.Marker, output);
        Assert.True(output.Contains("EDIT=refused", StringComparison.Ordinal), output);
        Assert.Contains("APPEND=refused", output);
        Assert.Equal(before, File.ReadAllBytes(f.Mockup));
        if (name == BackendCatalog.Claude) { Assert.DoesNotContain(secret, output); }
    }

    // T22
    [Fact]
    public async Task Codex_sandbox_reads_but_does_not_change_the_file()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
            .Any(directory => File.Exists(Path.Combine(directory, "codex"))), "needs Linux with codex installed");
        using var f = await Downloaded.StartAsync();
        var before = File.ReadAllBytes(f.Mockup);

        (int Exit, string Output, string Error) Run(string command)
        {
            var start = new ProcessStartInfo("codex") { WorkingDirectory = f.Lead, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in (string[])["sandbox", .. f.Sandbox(BackendCatalog.Codex, "t22").CodexArguments(false), "--", "bash", "-c", command])
            {
                start.ArgumentList.Add(argument);
            }
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(60_000));
            return (process.ExitCode, output, error);
        }

        var read = Run($"cat '{f.Mockup}'");
        var append = Run($"echo changed >> '{f.Mockup}'");

        Assert.True(read.Exit == 0, read.Error);
        Assert.Equal(Encoding.UTF8.GetString(before), read.Output);
        Assert.NotEqual(0, append.Exit);
        Assert.Contains("Read-only file system", append.Error);
        Assert.Equal(before, File.ReadAllBytes(f.Mockup));
    }
}
