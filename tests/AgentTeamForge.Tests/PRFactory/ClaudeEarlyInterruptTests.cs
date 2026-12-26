using AgentTeamForge.Business;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;
using AgentTeamForge.DAL.Sqlite;
using AgentTeamForge.Host.Features.PRFactory;
using AgentTeamForge.Tests.Support;

namespace AgentTeamForge.Tests.PRFactory;

/// <summary>Sets CLAUDE_CONFIG_DIR of the test process, so it does not run next to other tests.</summary>
[CollectionDefinition(nameof(ClaudeEarlyInterruptTests), DisableParallelization = true)]
[Collection(nameof(ClaudeEarlyInterruptTests))]
public sealed class ClaudeEarlyInterruptTests
{
    [Fact]
    public async Task Interrupt_waits_for_the_first_transcript_and_the_session_resumes()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the fake Claude is a shell script");
        var cancel = TestContext.Current.CancellationToken;
        using var dir = new TempStateDir();
        var gate = dir.File("gate");
        var script = dir.File("claude");
        // Like Claude: the session id exists from the start, but a resume fails until the transcript is written.
        File.WriteAllText(script, $$"""
            #!/usr/bin/env bash
            cat >/dev/null
            session="${@: -1}"
            transcript='{{dir.File("config")}}'/projects/p/"$session".jsonl
            if [[ " $* " == *" --resume "* ]]; then
              [ -s "$transcript" ] || exit 1
              printf '{"type":"result","subtype":"success","is_error":false,"result":"corrected","session_id":"%s"}\n' "$session"
              exit 0
            fi
            while [ ! -e '{{gate}}' ]; do sleep 0.05; done
            mkdir -p "$(dirname "$transcript")" && echo '{}' > "$transcript"
            exec sleep 60
            """.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var previous = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", dir.File("config"));
        try
        {
            using var rig = new MessageInterruptTests.Rig(agent: PRFactoryAgentType.ClaudeCode);
            using var dispatcher = new DispatchJob(rig.Store, new BackendCatalog().Register(BackendCatalog.Claude, () => new ClaudeCodeBackend(script)),
                new SpikeLimits(), DurabilityCheckpoints.None, new AdmissionGate(), rig.H.Logs.Add);
            var stop = new StopJob(rig.Store, new BoundPrincipal("prfactory", "connector", "connector-lead"), dispatcher.CancelRunning,
                interruptRunning: dispatcher.InterruptRunning, signal: dispatcher.Signal, interruptOnlyRunning: true);
            rig.Interrupt = id => stop.Execute(id, true);
            rig.Block = dispatcher.InterruptBlock;
            var accept = new AcceptJob(rig.Store, new BoundPrincipal("prfactory", "connector", "connector-lead"), new SpikeLimits(), true,
                new AdmissionGate(), [BackendCatalog.Claude], _ => ["opus"]);
            await rig.H.Adapter(submit: request => accept.Execute(request with { Model = "opus", Effort = "high" }), clock: rig.Clock)
                .TickAsync(ChainHarness.Machine, cancel);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            var loop = dispatcher.RunAsync(lifetime.Token);
            var lead = rig.TurnsOf("lead")[0].JobId;
            await Bounded.Until(() => rig.Job(lead).SessionId is not null, "the first turn to run");
            var m = rig.Send();

            await rig.Tick();
            Assert.Equal(JobStatus.Running, rig.Job(lead).Status);
            rig.Clock.Advance(TimeSpan.FromSeconds(11));
            await rig.Tick();
            Assert.Equal(JobStatus.Running, rig.Job(lead).Status);
            Assert.Equal(("starting", "interrupt_unconfirmed"), (rig.State(m), rig.Reason(m)));

            File.WriteAllText(gate, "");
            await Bounded.Until(() => Directory.Exists(dir.File("config"))
                && Directory.EnumerateFiles(dir.File("config"), "*.jsonl", SearchOption.AllDirectories).Any(f => new FileInfo(f).Length > 0),
                "the first transcript");
            await rig.Tick();
            await Bounded.Until(() => rig.Turn(m).Status is not (JobStatus.Queued or JobStatus.Running), "the message turn to end");

            Assert.Equal((JobStatus.Cancelled, "interrupted"), (rig.Job(lead).Status, rig.Job(lead).ReasonCode));
            Assert.Equal((JobStatus.Completed, "corrected"), (rig.Turn(m).Status, rig.Turn(m).ResultText));
            Assert.Equal(rig.Job(lead).SessionId, rig.Turn(m).SessionId);
            await lifetime.CancelAsync();
            try { await loop; }
            catch (OperationCanceledException) { }
        }
        finally { Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", previous); }
    }
}
