using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Business.Features.Recovery;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.Tests.Load;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.Features.Jobs;

public sealed class SessionFenceTests
{
    [Fact]
    public void Session_peers_contain_the_same_session_and_descendants_of_one_backend_only()
    {
        using var f = new JobFixture();
        string Add(string key, string backend, string? session, string? parent = null)
        {
            var id = f.Submit(key).JobId;
            using var db = LoadDatabase.Open(f.DatabasePath);
            LoadDatabase.Execute(db, "UPDATE jobs SET backend=$b,session_id=$s,parent_job_id=$p WHERE job_id=$id",
                ("$id", id), ("$b", backend), ("$s", session), ("$p", parent));
            return id;
        }
        var root = Add("root", "claude", "s1");
        var follow = Add("follow", "claude", "s1", root);
        var queued = Add("queued", "claude", null, follow);
        var others = new[] { Add("codex", "codex", "s1"), Add("s2", "claude", "s2"), Add("alone", "claude", null) };
        string[] group = [root, follow, queued];

        foreach (var id in group)
        {
            Assert.Equal(group.Order(StringComparer.Ordinal), f.Store.GetSessionJobs(id).Order(StringComparer.Ordinal));
        }
        f.Store.FenceSession(follow);

        Assert.All(group, id => Assert.True(f.Store.IsSessionFenced(id)));
        Assert.All(others, id => Assert.False(f.Store.IsSessionFenced(id)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Unreadable_known_pid_keeps_fence_across_restart_until_exit_or_reuse_is_proven(bool reused, bool accessDenied)
    {
        if (!OperatingSystem.IsLinux()) { return; }
        using var f = new JobFixture();
        var parent = f.Submit("a");
        var a = f.Store.BeginNextAttempt()!;
        var ar = new RunRef(a.Job.JobId, a.RunId, a.Generation, a.Correlation);
        f.Store.RecordSession(ar, "native-session");
        f.Store.Complete(ar, "done");
        var unreadable = true;
        var ownedPid = 0;
        byte[] ReadEnvironment(int pid)
        {
            // An inaccessible unrelated PID must never become a global fence.
            if (pid == Environment.ProcessId || (pid == ownedPid && unreadable))
            {
                if (accessDenied) { throw new UnauthorizedAccessException(); }
                throw new IOException("identity unavailable");
            }
            return File.ReadAllBytes($"/proc/{pid}/environ");
        }
        var follow = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept(), readProcessEnvironment: ReadEnvironment);
        var b = follow.Execute(new FollowUpRequest(parent.JobId, "second", "b")).Job!;
        var c = follow.Execute(new FollowUpRequest(parent.JobId, "third", "c")).Job!;
        var claim = f.Store.BeginNextAttempt()!;
        Assert.Equal(b.JobId, claim.Job.JobId);
        var br = new RunRef(b.JobId, claim.RunId, claim.Generation, claim.Correlation);
        var info = new System.Diagnostics.ProcessStartInfo("sleep", ["300"]) { UseShellExecute = false };
        AgentTeamForge.Business.Features.Agents.Backends.OrphanedBackendProcess.Mark(info,
            reused ? Guid.NewGuid().ToString("N") : claim.Correlation);
        using var process = System.Diagnostics.Process.Start(info)!;
        ownedPid = process.Id;
        try
        {
            f.Store.RecordBackendEvidence(br, ownedPid, false);
            f.Store.EndUnsuccessfully(br, JobStatus.NeedsReconciliation, "backend_eof");
            Assert.Equal(JobErrors.ParentNotReady, follow.Execute(new FollowUpRequest(parent.JobId, "fourth", "d")).Error);
            Assert.Null(f.Store.BeginNextAttempt());

            var restarted = f.NewStore();
            new RecoverOnStartup(restarted).Execute();
            follow = new FollowUpJob(restarted, JobFixture.Operator, f.Accept(restarted), readProcessEnvironment: ReadEnvironment);
            Assert.Equal(JobErrors.ParentNotReady, follow.Execute(new FollowUpRequest(parent.JobId, "fourth", "d")).Error);
            Assert.True(restarted.IsSessionFenced(parent.JobId));
            Assert.Null(restarted.BeginNextAttempt());
            Assert.False(process.HasExited);
            var unrelated = f.Submit("unrelated");
            Assert.Equal(unrelated.JobId, restarted.BeginNextAttempt()!.Job.JobId);
            Assert.Equal(JobStatus.Queued, restarted.GetJob(c.JobId)!.Status);

            if (reused) { unreadable = false; } // Different readable marker proves PID reuse.
            else
            {
                process.Kill();
                process.WaitForExit(); // Even a failed identity read now has independent exit proof.
            }
            Assert.Equal("accepted", follow.Execute(new FollowUpRequest(parent.JobId, "fourth", "d")).Outcome);
            Assert.False(restarted.IsSessionFenced(parent.JobId));
            Assert.Equal(c.JobId, restarted.BeginNextAttempt()!.Job.JobId);
            if (reused) { Assert.False(process.HasExited); }
        }
        finally
        {
            if (!process.HasExited) { process.Kill(); process.WaitForExit(); }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Uncertain_sibling_fences_native_session_before_its_own_session_is_recorded(bool recordSession, bool cancel)
    {
        using var f = new JobFixture();
        var parent = f.Submit("a");
        var a = f.Store.BeginNextAttempt()!;
        var ar = new RunRef(a.Job.JobId, a.RunId, a.Generation, a.Correlation);
        f.Store.RecordSession(ar, "native-session");
        f.Store.Complete(ar, "done");
        var follow = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept());
        var b = follow.Execute(new FollowUpRequest(parent.JobId, "second", "b")).Job!;
        var c = follow.Execute(new FollowUpRequest(parent.JobId, "third", "c")).Job!;
        var claim = f.Store.BeginNextAttempt()!;
        Assert.Equal(b.JobId, claim.Job.JobId);
        var br = new RunRef(b.JobId, claim.RunId, claim.Generation, claim.Correlation);
        if (recordSession) { f.Store.RecordSession(br, "native-session"); }
        if (cancel) { f.Store.Cancel(b.JobId, JobFixture.Operator.Principal, JobFixture.Operator.Team); }
        else { f.Store.EndUnsuccessfully(br, JobStatus.NeedsReconciliation, "interactive_control_failed"); }

        Assert.Null(f.Store.BeginNextAttempt());
        Assert.Equal(JobErrors.ParentNotReady, follow.Execute(new FollowUpRequest(parent.JobId, "fourth", "d")).Error);
        new RecoverOnStartup(f.NewStore()).Execute();
        Assert.Null(f.NewStore().BeginNextAttempt());
        var unrelated = f.Submit("unrelated");
        Assert.Equal(unrelated.JobId, f.Store.BeginNextAttempt()!.Job.JobId);
        Assert.Equal(JobStatus.Queued, f.Store.GetJob(c.JobId)!.Status);
        Assert.True(f.Store.TryFenceSessionForStop(parent.JobId));
        f.Store.ReconcileStoppedSession(parent.JobId);
        Assert.Equal(c.JobId, f.Store.BeginNextAttempt()!.Job.JobId);
        Assert.False(f.Store.TryFenceSessionForStop(parent.JobId));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Verified_headless_sibling_exit_releases_its_fence(bool cancelled)
    {
        using var f = new JobFixture();
        var parent = f.Submit("a");
        var a = f.Store.BeginNextAttempt()!;
        var ar = new RunRef(a.Job.JobId, a.RunId, a.Generation, a.Correlation);
        f.Store.RecordSession(ar, "native-session");
        f.Store.Complete(ar, "done");
        var follow = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept());
        var b = follow.Execute(new FollowUpRequest(parent.JobId, "second", "b")).Job!;
        var claim = f.Store.BeginNextAttempt()!;
        var br = new RunRef(b.JobId, claim.RunId, claim.Generation, claim.Correlation);
        var info = new System.Diagnostics.ProcessStartInfo("true") { UseShellExecute = false };
        AgentTeamForge.Business.Features.Agents.Backends.OrphanedBackendProcess.Mark(info, claim.Correlation);
        using var process = System.Diagnostics.Process.Start(info)!;
        f.Store.RecordBackendEvidence(br, process.Id, false);
        process.WaitForExit();
        if (cancelled) { f.Store.Cancel(b.JobId, JobFixture.Operator.Principal, JobFixture.Operator.Team); }
        else { f.Store.EndUnsuccessfully(br, JobStatus.NeedsReconciliation, "backend_eof"); }
        Assert.True(f.Store.IsSessionFenced(parent.JobId));

        var c = follow.Execute(new FollowUpRequest(parent.JobId, "third", "c"));
        Assert.Equal("accepted", c.Outcome);
        Assert.False(f.Store.IsSessionFenced(parent.JobId));
        Assert.Equal(c.Job!.JobId, f.Store.BeginNextAttempt()!.Job.JobId);
    }

    [Fact]
    public void Parent_not_ready_names_the_fencing_peer_and_says_to_stop_it()
    {
        using var f = new JobFixture();
        var parent = f.Submit("a");
        var a = f.Store.BeginNextAttempt()!;
        var ar = new RunRef(a.Job.JobId, a.RunId, a.Generation, a.Correlation);
        f.Store.RecordSession(ar, "native-session");
        f.Store.EndUnsuccessfully(ar, JobStatus.NeedsReconciliation, "interactive_delivery_not_confirmed");

        var refused = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept()).Execute(new FollowUpRequest(parent.JobId, "again", "b"));

        Assert.Equal(JobErrors.ParentNotReady, refused.Error);
        Assert.Contains(parent.JobId, refused.Detail);
        Assert.Contains("stop_job", refused.Detail);
    }

    static (JobView Job, RunRef Run) Started(JobFixture f)
    {
        var job = f.Submit("a");
        var claim = f.Store.BeginNextAttempt()!;
        var run = new RunRef(job.JobId, claim.RunId, claim.Generation, claim.Correlation);
        f.Store.RecordSession(run, "native-session");
        return (job, run);
    }

    [Fact]
    public void Follow_up_behind_an_uncertain_job_gives_reason_job_and_action()
    {
        using var f = new JobFixture();
        var (parent, run) = Started(f);
        f.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "daemon_restart_uncertain");

        var refused = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept()).Execute(new FollowUpRequest(parent.JobId, "again", "b"));

        Assert.Equal(JobErrors.ParentNotReady, refused.Error);
        Assert.Equal(JobReasons.ParentNeedsReconciliation, refused.ReasonCode);
        Assert.Equal(parent.JobId, refused.FencingJobId);
        Assert.Equal("stop_job", refused.Recovery!.Tool);
    }

    [Fact]
    public void Refusal_with_live_processes_keeps_the_reason_and_the_blocking_job()
    {
        using var f = new JobFixture();
        var (parent, run) = Started(f);
        f.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "daemon_restart_uncertain");

        var refused = AgentProcesses.StillRuns(JobErrors.ParentNotReadyResult(f.Store, parent.JobId, parentUnproven: true),
            parent.JobId, new(RunProof.Live, ["node (PID 1234)"]));

        Assert.Equal((JobErrors.ParentNotReady, JobReasons.ParentNeedsReconciliation, parent.JobId),
            (refused.Error, refused.ReasonCode, refused.FencingJobId));
        Assert.Contains("node (PID 1234)", refused.Detail, StringComparison.Ordinal);
        Assert.Equal(new JobRecovery("stop_agent", new(parent.JobId)), refused.Recovery);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Refusal_names_the_uncertain_job_not_the_queued_or_cancelled_one(bool olderCancelledFence)
    {
        using var f = new JobFixture();
        var (root, rootRun) = Started(f);
        f.Store.Complete(rootRun, "done");
        var follow = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept());
        var front = follow.Execute(new FollowUpRequest(root.JobId, "second", "b")).Job!;
        var claim = f.Store.BeginNextAttempt()!;
        var queued = follow.Execute(new FollowUpRequest(front.JobId, "third", "c") { Defer = true }).Job!;
        f.Store.EndUnsuccessfully(new(front.JobId, claim.RunId, claim.Generation, claim.Correlation),
            JobStatus.NeedsReconciliation, "daemon_restart_uncertain");
        if (olderCancelledFence)
        {
            using var db = LoadDatabase.Open(f.DatabasePath);
            LoadDatabase.Execute(db, "UPDATE jobs SET status='cancelled',session_fenced=1 WHERE job_id=$id", ("$id", root.JobId));
        }

        var refused = follow.Execute(new FollowUpRequest(queued.JobId, "fourth", "d") { Defer = true });

        Assert.Equal(JobErrors.ParentNotReady, refused.Error);
        Assert.Equal(JobReasons.ParentNeedsReconciliation, refused.ReasonCode);
        Assert.Equal(front.JobId, refused.FencingJobId);
    }

    [Fact]
    public void Refused_follow_up_creates_no_job_and_changes_nothing()
    {
        using var f = new JobFixture();
        var (parent, run) = Started(f);
        f.Store.EndUnsuccessfully(run, JobStatus.NeedsReconciliation, "daemon_restart_uncertain");
        var cancels = 0;
        (string, string)[] Jobs() => f.List().Execute(new ListJobsRequest()).Page!.Jobs.Select(j => (j.JobId, j.Status)).ToArray();
        var before = Jobs();

        var refused = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept(), _ => cancels++)
            .Execute(new FollowUpRequest(parent.JobId, "again", "b") { Interrupt = true, Defer = true });

        Assert.Equal(JobErrors.ParentNotReady, refused.Error);
        Assert.Equal(before, Jobs());
        Assert.Null(f.Store.BeginNextAttempt());
        Assert.Equal(0, cancels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Busy_or_cancelled_job_refusal_has_no_reconciliation_reason(bool cancelled)
    {
        using var f = new JobFixture();
        var (parent, _) = Started(f);
        if (cancelled)
        {
            f.Store.Cancel(parent.JobId, JobFixture.Operator.Principal, JobFixture.Operator.Team);
            f.Store.FenceSession(parent.JobId);
        }

        var refused = new FollowUpJob(f.Store, JobFixture.Operator, f.Accept()).Execute(new FollowUpRequest(parent.JobId, "again", "b"));

        Assert.Equal(JobErrors.ParentNotReady, refused.Error);
        Assert.Null(refused.ReasonCode);
    }
}
