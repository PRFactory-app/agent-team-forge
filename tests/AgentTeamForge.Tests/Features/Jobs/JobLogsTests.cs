using System.Text;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.Jobs;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Jobs;

public sealed class JobLogsTests
{
    static string AfterHeader(string log) => log[(log.IndexOf("===\n", StringComparison.Ordinal) + 4)..];

    [Theory]
    [InlineData("claude", "stdout")]
    [InlineData("codex", "stdout")]
    [InlineData("pi", "stdout")]
    [InlineData("cursor", "stdout")]
    [InlineData("droid", "stdout")]
    [InlineData("antigravity", "stdout")]
    [InlineData("claude", "transcript")]
    [InlineData("codex", "transcript")]
    public void Credentials_are_removed_for_every_backend_and_stream(string backend, string stream)
    {
        using var state = new TempStateDir();
        var logs = new JobLogs(state.Path);
        var write = logs.BeginRun("job", "run", backend);

        write(stream, "Bearer abc123xyz\n"u8.ToArray());
        write(stream, "https://user:pass@example.org/path\n"u8.ToArray());

        Assert.Equal($"[{stream}]\nBearer [redacted]\n[{stream}]\nhttps://[redacted]@example.org/path\n", AfterHeader(logs.Read("job").Text));
    }

    [Fact]
    public void Stderr_and_lines_that_are_not_json_are_cleaned()
    {
        using var state = new TempStateDir();
        var logs = new JobLogs(state.Path);
        var first = logs.BeginRun("first", "run", "claude");
        var second = logs.BeginRun("second", "run", "codex");
        second("stdout", "Bearer secondjob"u8.ToArray());
        var stderr = "Bearer stderrsecret1\n"u8.ToArray();
        var stdout = "plain Bearer plainsecret1\n{\"password\":\"jsonsecret1\nBearer lastsecret1"u8.ToArray();

        for (var i = 0; i < Math.Max(stderr.Length, stdout.Length); i += 7)
        {
            if (i < stdout.Length) { first("stdout", stdout.AsMemory(i, Math.Min(7, stdout.Length - i))); }
            if (i < stderr.Length) { first("stderr", stderr.AsMemory(i, Math.Min(7, stderr.Length - i))); }
        }
        first("stderr", ReadOnlyMemory<byte>.Empty);
        first("stdout", ReadOnlyMemory<byte>.Empty);
        second("stdout", "secret\n"u8.ToArray());

        var text = logs.Read("first").Text;
        Assert.Contains("[stderr]\nBearer [redacted]\n", text, StringComparison.Ordinal);
        Assert.Contains("[stdout]\nplain Bearer [redacted]\n", text, StringComparison.Ordinal);
        Assert.Contains("[stdout]\n{\"password\":[redacted]\n", text, StringComparison.Ordinal);
        Assert.Contains("[stdout]\nBearer [redacted]\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secondjob", text, StringComparison.Ordinal);
        Assert.Equal("[stdout]\nBearer [redacted]\n", AfterHeader(logs.Read("second").Text));
    }

    [Fact]
    public void Output_and_activity_show_clean_entries_in_order()
    {
        using var f = new JobFixture();
        var accept = new AcceptJob(f.Store, JobFixture.Operator, f.Limits, true, f.Admission, ["claude"]);
        var job = accept.Execute(new SubmitJobRequest("activity", "hello", null, false) { Backend = "claude" }).Job!;
        var logs = new JobLogs(Path.GetDirectoryName(f.DatabasePath)!);
        var write = logs.BeginRun(job.JobId, "run-1", "claude");
        foreach (var message in new[] { "first", "second Bearer activitysecret2", "third Bearer activitysecret3" })
        {
            write("stdout", Encoding.UTF8.GetBytes("{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"" + message + "\"}]}}\n"));
        }
        var endpoint = new JobsEndpoint(accept, f.Get(), new FollowUpJob(f.Store, JobFixture.Operator, accept), f.List(),
            new StopJob(f.Store, JobFixture.Operator, _ => { }), new DurabilityCheckpoints(null), () => { }, logs: logs);

        var activity = endpoint.Handle(new IpcRequest { Op = IpcProtocol.JobActivity, JobId = job.JobId }).Activity!;
        var output = endpoint.Handle(new IpcRequest { Op = IpcProtocol.JobOutput, JobId = job.JobId, Offset = 0 }).Output!.Text;
        var listed = Assert.Single(new ListJobs(f.Store, JobFixture.Operator, logs).Execute(new ListJobsRequest()).Page!.Jobs);

        Assert.Equal(["first", "second Bearer [redacted]", "third Bearer [redacted]"], activity.Entries.Select(e => e.Text));
        Assert.True(output.IndexOf("first", StringComparison.Ordinal) < output.IndexOf("second Bearer [redacted]", StringComparison.Ordinal));
        Assert.True(output.IndexOf("second Bearer", StringComparison.Ordinal) < output.IndexOf("third Bearer [redacted]", StringComparison.Ordinal));
        Assert.DoesNotContain("activitysecret", output, StringComparison.Ordinal);
        Assert.Equal("third Bearer [redacted]", listed.LastActivity);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void Short_header_after_daemon_kill_does_not_break_listing_and_is_repaired_on_append(int bytes)
    {
        using var f = new JobFixture();
        var job = f.Submit("interrupted-log");
        var state = Path.GetDirectoryName(f.DatabasePath)!;
        var directory = Path.Combine(state, "logs");
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, job.JobId + ".log"), new byte[bytes]);
        var logs = new JobLogs(state);

        Assert.Equal(job.JobId, Assert.Single(new ListJobs(f.Store, JobFixture.Operator, logs)
            .Execute(new ListJobsRequest()).Page!.Jobs).JobId);
        Assert.Null(logs.LastActivity(job.JobId, "fake"));

        var write = logs.BeginRun(job.JobId, "run-2", "fake");
        write("stdout", "resumed\n"u8.ToArray());
        Assert.Contains("resumed", logs.Read(job.JobId).Text);
    }

    [Fact]
    public void Raw_output_is_available_through_authorized_endpoint_while_job_is_running()
    {
        using var f = new JobFixture();
        var job = f.Submit("logged");
        var state = Path.GetDirectoryName(f.DatabasePath)!;
        var logs = new JobLogs(state);
        var write = logs.BeginRun(job.JobId, "run-1", "codex");
        write("stdout", "hello\n"u8.ToArray());
        write("stderr", "warning\n"u8.ToArray());

        var accept = f.Accept();
        var endpoint = new JobsEndpoint(accept, f.Get(), new FollowUpJob(f.Store, JobFixture.Operator, accept), f.List(),
            new StopJob(f.Store, JobFixture.Operator, _ => { }), new DurabilityCheckpoints(null), () => { }, logs: logs);
        var mcp = endpoint.Handle(new IpcRequest { Op = IpcProtocol.JobGet, JobId = job.JobId });
        Assert.Null(mcp.Job!.Instruction);
        var web = endpoint.Handle(new IpcRequest { Op = IpcProtocol.JobGet, JobId = job.JobId, IncludeInstruction = true });
        Assert.NotNull(web.Job!.Instruction);
        var response = endpoint.Handle(new IpcRequest { Op = IpcProtocol.JobOutput, JobId = job.JobId, Offset = 0 });
        Assert.True(response.Ok);
        Assert.Contains("hello\n", response.Output!.Text);
        Assert.Contains("warning\n", response.Output.Text);
        Assert.Equal(Encoding.UTF8.GetBytes(response.Output.Text), Convert.FromBase64String(response.Output.DataBase64));

        var denied = new JobsEndpoint(accept, f.Get(new("someone-else", "spike-team", "fake-agent")),
            new FollowUpJob(f.Store, JobFixture.Operator, accept), f.List(), new StopJob(f.Store, JobFixture.Operator, _ => { }), new DurabilityCheckpoints(null), () => { }, logs: logs)
            .Handle(new IpcRequest { Op = IpcProtocol.JobOutput, JobId = job.JobId });
        Assert.False(denied.Ok);
        Assert.Equal(JobErrors.NotFound, denied.Error);
    }

    [Fact]
    public void Last_activity_is_the_reported_reason_not_the_trailing_stderr_line()
    {
        using var f = new JobFixture();
        var logs = new JobLogs(Path.GetDirectoryName(f.DatabasePath)!);
        var write = logs.BeginRun("job", "run", "pi");
        write("stderr", "No API key found for the selected model.\nUse /login. See:\n  /opt/pi/docs/models.md\n"u8.ToArray());
        Assert.Equal("/opt/pi/docs/models.md", logs.LastActivity("job", "pi"));

        write("status", "Pi has no login or API key for the selected model; run `pi` and /login.\n"u8.ToArray());

        Assert.StartsWith("Pi has no login", logs.LastActivity("job", "pi"), StringComparison.Ordinal);
    }

    [Fact]
    public void Cap_trims_to_a_bounded_tail_and_keeps_absolute_offsets()
    {
        using var f = new JobFixture();
        var state = Path.GetDirectoryName(f.DatabasePath)!;
        var logs = new JobLogs(state);
        var write = logs.BeginRun("job", "run", "codex");
        write("stdout", "first\n"u8.ToArray());
        var chunk = new byte[JobLogs.MaxReadBytes];
        Array.Fill(chunk, (byte)'x');
        chunk[^1] = (byte)'\n';
        for (var i = 0; i < JobLogs.MaxLogBytes / chunk.Length + 2; i++)
        {
            write("stdout", chunk);
        }
        write("stderr", "tail"u8.ToArray());
        write("stderr", ReadOnlyMemory<byte>.Empty);
        var written = logs.Read("job").EndOffset;

        var path = Path.Combine(state, "logs", "job.log");
        var bodyLength = new FileInfo(path).Length - 29;
        Assert.InRange(bodyLength, JobLogs.TrimmedLogBytes, JobLogs.MaxLogBytes);
        var read = logs.Read("job", 0, 16);
        Assert.True(read.Truncated);
        Assert.Equal(written, read.EndOffset);
        Assert.Equal(read.EndOffset - bodyLength, read.StartOffset);
        Assert.Equal(read.StartOffset + 16, read.NextOffset);
        Assert.Equal("tail\n", logs.Read("job", read.EndOffset - 5).Text);
        Assert.DoesNotContain("first", logs.Read("job", read.StartOffset).Text);
    }

    [Fact]
    public void Activity_call_checks_job_access_and_pages_plain_capture()
    {
        using var f = new JobFixture();
        var job = f.Submit("activity");
        var logs = new JobLogs(Path.GetDirectoryName(f.DatabasePath)!, plainOutput: true);
        var write = logs.BeginRun(job.JobId, "run-1", "claude");
        write("stdout", "first\nsecond\n"u8.ToArray());
        var accept = f.Accept();
        var endpoint = new JobsEndpoint(accept, f.Get(), new FollowUpJob(f.Store, JobFixture.Operator, accept), f.List(),
            new StopJob(f.Store, JobFixture.Operator, _ => { }), new DurabilityCheckpoints(null), () => { }, logs: logs);
        var first = endpoint.Handle(new IpcRequest { Op = IpcProtocol.JobActivity, JobId = job.JobId, Limit = 1 });
        Assert.True(first.Ok);
        Assert.Equal("first", Assert.Single(first.Activity!.Entries).Text);
        var next = endpoint.Handle(new IpcRequest { Op = IpcProtocol.JobActivity, JobId = job.JobId, AfterCursor = first.Activity.NextCursor, Limit = 1 });
        Assert.Equal("second", Assert.Single(next.Activity!.Entries).Text);

        var denied = new JobsEndpoint(accept, f.Get(new("someone-else", "spike-team", "fake-agent")),
            new FollowUpJob(f.Store, JobFixture.Operator, accept), f.List(), new StopJob(f.Store, JobFixture.Operator, _ => { }),
            new DurabilityCheckpoints(null), () => { }, logs: logs)
            .Handle(new IpcRequest { Op = IpcProtocol.JobActivity, JobId = job.JobId });
        Assert.Equal(JobErrors.NotFound, denied.Error);
    }
}
