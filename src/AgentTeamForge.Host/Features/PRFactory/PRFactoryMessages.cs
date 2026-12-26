using AgentTeamForge.DAL.Features.Jobs;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>Ticket-page messages: the interrupt request and the state that PRFactory shows.</summary>
public sealed partial class PRFactoryWorkItems
{
    internal const string ContinueInstruction = "[AgentTeamForge] If your previous turn was stopped before it was finished, that was done to deliver the message above; your file changes are kept. Follow the message first. Then finish the remaining work of your original task for this phase, unless the message changes or stops that task. End with the final message that the original task asks for, not with a report about this message.";

    const string InterruptUnsupported = "interrupt_unsupported";
    const string DaemonRestartUncertain = "daemon_restart_uncertain";
    static readonly TimeSpan LateStart = TimeSpan.FromSeconds(10);
    // Commands refused because the queue was full. The adapter is built for one tick, and a pending command is tried in each.
    readonly HashSet<Guid> queueRefused = [];

    IEnumerable<HumanWaitRecord> Waits(Guid workItemId, string member) =>
        humanWaits?.ForTeam(server, workItemId).Where(w => w.Member == member) ?? [];

    /// <summary>A question with no answer turn yet; a new turn would make it stale and fail the phase.</summary>
    bool AwaitsAnswer(Guid workItemId, string member) => Waits(workItemId, member)
        .Any(w => w.Status is not ("applied" or "failed" or "cancelled") && w.ResumedJobId is null);

    static bool Unended(string status) => status is JobStatus.Queued or JobStatus.Running or JobStatus.NeedsReconciliation;

    /// <summary>
    /// Stops the turn that runs before an interrupting message, if that is possible now. A repeated call is safe: an ended
    /// turn is not changed, and a native interrupt keeps its first request.
    /// </summary>
    async Task TryInterruptAsync(PRFactoryWorkItem item, Guid commandId, CancellationToken ct)
    {
        if (teams.Message(server, item.Id, commandId) is not { Interrupt: true, Final: false, MessageJob: { } messageJob } message
            || message.Reason == InterruptUnsupported
            || getJob(messageJob) is not { Status: JobStatus.Queued, ParentJobId: { } parentId }
            || getJob(parentId) is not { } parent || !Unended(parent.Status)) { return; }

        void Unsupported() => teams.SetMessageState(server, item.Id, commandId, PRFactoryMessageState.Waiting, InterruptUnsupported);

        // An earlier message that is not confirmed could be lost from the session history; an answer must not be stopped.
        var carriesMessage = teams.AllMessages(server, item.Id).Any(m => m.MessageJob == parentId);
        if (parent.Status == JobStatus.Queued && parent.Options.Contains(";queue_first=1", StringComparison.Ordinal)
            || carriesMessage && !(teams.LatestRun(parentId)?.Acked ?? false)
            || Waits(item.Id, message.Member).Any(w => w.ResumedJobId == parentId))
        {
            Unsupported();
            return;
        }
        if (parent.Status != JobStatus.Running || interruptJob is null || interruptBlock is null) { return; }
        var block = interruptBlock(parent);
        if (block == "unsupported") { Unsupported(); }
        if (block is not null) { return; }
        await Guard(item.Id, () =>
        {
            // Recorded first: it tells this turn apart from other cancelled turns, also after a crash.
            teams.SetInterruptedJob(server, item.Id, commandId, parentId);
            if (interruptJob(parentId).Error is { } error)
            {
                log?.Invoke($"PRFactory work item {item.Id:D} interrupt of {parentId} failed: {error}");
            }
            return Task.CompletedTask;
        }, ct);
    }

    /// <summary>The state rules; the first match wins.</summary>
    (string State, string? Reason) MessageState(PRFactoryWorkItem item, PRFactoryMessage message)
    {
        if (teams.CommandReceipt(server, item.Id, message.CommandId) is { Accepted: false } rejected)
        {
            return (PRFactoryMessageState.NotDelivered, rejected.Reason);
        }
        var now = clock.GetUtcNow();
        var late = now - message.CreatedAt >= LateStart;
        bool Unconfirmed() => teams.AllMessages(server, item.Id).Any(m => m.Member == message.Member
            && m.InterruptedJob is { } stopped
            && (getJob(stopped)?.Status == JobStatus.NeedsReconciliation
                || now - m.CreatedAt >= LateStart && teams.IsSessionFencedJob(stopped)));
        bool AccountClosed(string backend) => accounts is not null && !accounts.CanStart(backend, DefaultAccount, now);

        if (message.MessageJob is not { } jobId)
        {
            if (teams.External(server, item.Id, message.Member) is not null)
            {
                return (PRFactoryMessageState.Waiting, message.Interrupt ? InterruptUnsupported : null);
            }
            if (late && queueRefused.Contains(message.CommandId)) { return (PRFactoryMessageState.Waiting, "no_capacity"); }
            if (AwaitsAnswer(item.Id, message.Member))
            {
                return (PRFactoryMessageState.Waiting, message.Interrupt ? InterruptUnsupported : null);
            }
            if (Unconfirmed()) { return (PRFactoryMessageState.Waiting, "interrupt_unconfirmed"); }
            var latest = teams.ManagedMembers(server, item.Id).LastOrDefault(m => m.Member == message.Member)?.JobId;
            var current = latest is null ? null : getJob(latest);
            if (current is null || Unended(current.Status) || !late) { return (PRFactoryMessageState.Waiting, null); }
            return (PRFactoryMessageState.Waiting, AccountClosed(current.Backend) ? "account_limit" : "no_capacity");
        }

        if (getJob(jobId) is not { } job) { return (PRFactoryMessageState.NotDelivered, "not_found"); }
        var run = teams.LatestRun(jobId);
        if (job.Status == JobStatus.Completed || run is { Acked: true }) { return (PRFactoryMessageState.Started, null); }
        // A headless turn has no earlier confirmation: its end proves the delivery if the prompt was written.
        // A daemon restart is not such an end: the agent may never have read the pipe.
        var written = job.ReasonCode is not ("backend_delivery_failed" or "session_expired" or "backend_failed");
        var restarted = job.ReasonCode is DaemonRestartUncertain or DaemonRestartAgentGone;
        if (job.Status is JobStatus.Failed or JobStatus.NeedsReconciliation && written && !restarted && run is { HasProcess: true, PromptSent: true })
        {
            return (PRFactoryMessageState.Started, null);
        }
        if (job.Status == JobStatus.Running) { return (PRFactoryMessageState.Starting, null); }
        // Unresolved: nothing proves whether the agent has the message.
        if (written && (job.Status == JobStatus.NeedsReconciliation
            || job is { Status: JobStatus.Failed, ReasonCode: DaemonRestartAgentGone } && run is { PromptSending: true }))
        {
            return (PRFactoryMessageState.Starting, null);
        }
        if (job.Status != JobStatus.Queued) { return (PRFactoryMessageState.NotDelivered, job.ReasonCode ?? job.Status); }

        var parent = job.ParentJobId is { } parentId ? getJob(parentId) : null;
        var behind = parent is not null && Unended(parent.Status);
        if (behind && message.Interrupt && message.Reason == InterruptUnsupported) { return (PRFactoryMessageState.Waiting, InterruptUnsupported); }
        if (Unconfirmed()) { return (PRFactoryMessageState.Starting, "interrupt_unconfirmed"); }
        // The running turn cannot be stopped yet, so the agent may still work on it.
        if (late && message.Interrupt && parent is { Status: JobStatus.Running } && parent.JobId != message.InterruptedJob
            && interruptBlock?.Invoke(parent) == "not_yet")
        {
            return (PRFactoryMessageState.Starting, "interrupt_unconfirmed");
        }
        if (behind && parent!.JobId != message.InterruptedJob) { return (PRFactoryMessageState.Waiting, null); }
        return (PRFactoryMessageState.Starting, !late ? null : AccountClosed(job.Backend) ? "account_limit" : "no_capacity");
    }

    void RefreshMessage(PRFactoryWorkItem item, Guid commandId)
    {
        if (teams.Message(server, item.Id, commandId) is not { Final: false } message) { return; }
        var (state, reason) = MessageState(item, message);
        teams.SetMessageState(server, item.Id, commandId, state, reason);
    }

    async Task AdvanceMessagesAsync(PRFactoryWorkItem item, CancellationToken ct)
    {
        if (item.LeaseToken is not Guid lease) { return; }
        var open = teams.OpenMessages(server, item.Id);
        if (open.Count == 0) { return; }
        foreach (var row in open)
        {
            await TryInterruptAsync(item, row.CommandId, ct);
            RefreshMessage(item, row.CommandId);
        }
        if (!await client.SupportsMessageInterruptAsync(ct)) { return; }
        foreach (var row in open)
        {
            var message = teams.Message(server, item.Id, row.CommandId)!;
            if (message.ReportedRevision >= message.Revision) { continue; }
            var jobId = message.MessageJob ?? teams.ManagedMembers(server, item.Id).LastOrDefault(m => m.Member == message.Member)?.JobId;
            if (jobId is null || getJob(jobId) is not { } job) { continue; } // External: its acknowledgement carries the state.
            var batch = new PRFactoryStreamBatch(lease, $"message:{message.CommandId:D}:{message.Revision}",
                [new("message", item.Id.ToString("D"), message.Member, job.Backend, null, item.RepositoryId, message.Member == "lead" ? null : "lead")
                {
                    CommandId = message.CommandId,
                    DeliveryState = message.State,
                    DeliveryReason = message.Reason,
                }], []);
            try
            {
                await Guard(item.Id, () => client.UploadStreamAsync(item.Id, batch, ct), ct);
            }
            catch (PRFactoryStreamRejectedException ex)
            {
                // A status event must never fail the phase.
                log?.Invoke($"PRFactory work item {item.Id:D} message event rejected ({(int)ex.StatusCode}); server answered {ex.Refusal}");
            }
            teams.MarkMessageReported(server, item.Id, message.CommandId, message.Revision);
        }
    }
}
