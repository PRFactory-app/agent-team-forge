using System.Text.Json;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;

namespace AgentTeamForge.Host.Features.PRFactory;

public sealed partial class PRFactoryWorkItems
{
    async Task AdvanceCommandsAsync(PRFactoryWorkItem item, CancellationToken ct)
    {
        if (item.LeaseToken is not Guid lease) { return; }
        foreach (var command in await client.DrainCommandsAsync(item.Id, lease, ct))
        {
            teams.SavePendingCommand(server, item.Id, command.CommandId,
                JsonSerializer.Serialize(command, PRFactoryWorkItemJson.Default.PRFactoryCommand),
                teams.ManagedMembers(server, item.Id).LastOrDefault(m => m.Member == command.TargetAgentName)?.JobId);
        }
        // Stop first, including commands drained on an earlier tick while a member was unjoined.
        var pending = teams.PendingCommands(server, item.Id)
            .Select(p => (Row: p, Command: JsonSerializer.Deserialize(p.Payload, PRFactoryWorkItemJson.Default.PRFactoryCommand)!))
            .OrderByDescending(p => p.Command.Kind.Equals("KillAgent", StringComparison.OrdinalIgnoreCase));
        // Judged before the loop: the first accepted message already ends the wait.
        var waiting = pending.Any(p => p.Command.Kind.Equals("SendMessage", StringComparison.OrdinalIgnoreCase))
            && await StepWaitsAsync(item);
        var acks = new List<PRFactoryCommandAck>();
        var handled = new List<(Guid CommandId, PRFactoryCommandReceipt Receipt, bool IsMessage, bool Replayed)>();
        foreach (var (row, command) in pending)
        {
            var receipt = teams.CommandReceipt(server, item.Id, command.CommandId);
            var replayed = receipt is not null;
            var sendsMessage = command.Kind.Equals("SendMessage", StringComparison.OrdinalIgnoreCase) && command.QuestionId is null;
            var message = sendsMessage
                ? teams.EnsureMessage(server, item.Id, command.CommandId, command.TargetAgentName, command.Interrupt == true, clock.GetUtcNow())
                : null;
            if (receipt is null)
            {
                var external = teams.External(server, item.Id, command.TargetAgentName);
                var kill = command.Kind.Equals("KillAgent", StringComparison.OrdinalIgnoreCase);
                var send = command.Kind.Equals("SendMessage", StringComparison.OrdinalIgnoreCase);
                if (!kill && !send) { receipt = new(false, "unknown_kind"); }
                else if (send && command.QuestionId is { } questionId && interaction is not null)
                {
                    // A correlated answer: ACK means a durable reservation, not that the agent consumed it.
                    var answered = new HumanWaitResult(null, JobErrors.DaemonUnhealthy);
                    await Guard(item.Id, () =>
                    {
                        answered = interaction.Answer(server, item.Id, command.TargetAgentName, questionId, command.CommandId,
                            command.Text ?? "", MaxIterations(item, command.TargetAgentName), DateTimeOffset.UtcNow);
                        return Task.CompletedTask;
                    }, ct);
                    receipt = new(answered.Error is null, answered.Error);
                }
                else if (external is not null)
                {
                    if (kill)
                    {
                        var revoked = externalTeam!.RevokeMember(external.TeamId, external.ActualName);
                        receipt = new(revoked, revoked ? null : "member_not_found");
                        if (revoked) { teams.MarkExternalClosed(server, item.Id, external.Member); }
                    }
                    else if (external.Closed) { receipt = new(false, "member_closed"); }
                    else
                    {
                        AgentTeamForge.Business.Features.External.ExternalResult sent = null!;
                        await Guard(item.Id, () =>
                        {
                            sent = externalTeam!.SendToMemberOnce(external.TeamId, external.ActualName, command.Text, "prfactory", command.CommandId.ToString("D"));
                            return Task.CompletedTask;
                        }, ct);
                        if (sent.Error == "member_not_found" && !externalTeam!.HasLeft(external.TeamId, external.ActualName))
                        {
                            RefreshMessage(item, command.CommandId);
                            continue;
                        }
                        receipt = new(sent.Ok, sent.Error == "member_not_found" ? "member_left" : sent.Error);
                    }
                }
                else if (row.ParentJob is { } parent)
                {
                    JobResult outcome;
                    if (kill)
                    {
                        // Stop every turn, including a deferred follow-up accepted before this command.
                        // Mark first: an idle (completed) member has nothing to cancel, yet must stay closed.
                        teams.MarkManagedKilled(server, item.Id, command.TargetAgentName);
                        outcome = JobResult.Fail("member_not_found");
                        foreach (var member in teams.ManagedMembers(server, item.Id).Where(m => m.Member == command.TargetAgentName).Reverse())
                        {
                            outcome = cancelAndClose?.Invoke(member.JobId) ?? JobResult.Fail(JobErrors.DaemonUnhealthy);
                            if (outcome.Error is not null) { break; }
                        }
                    }
                    // An interrupted turn is cancelled, but its agent is not closed.
                    else if (teams.IsManagedKilled(server, item.Id, command.TargetAgentName)
                        || getJob(parent) is { Status: JobStatus.Cancelled, ReasonCode: not "interrupted" })
                    {
                        outcome = JobResult.Fail("member_closed");
                    }
                    // Rejected before any effect, so a running turn is not stopped for it.
                    else if (getJob(parent)?.Backend == BackendCatalog.Antigravity)
                    {
                        outcome = JobResult.Fail("follow_up_unsupported");
                    }
                    else if (AwaitsAnswer(item.Id, command.TargetAgentName))
                    {
                        RefreshMessage(item, command.CommandId);
                        continue;
                    }
                    else
                    {
                        var accepted = JobResult.Fail(JobErrors.DaemonUnhealthy);
                        await Guard(item.Id, () =>
                        {
                            var text = command.Text ?? "";
                            var interrupt = message!.Interrupt;
                            if (interrupt && !string.IsNullOrWhiteSpace(text)) { text += "\n\n" + ContinueInstruction; }
                            accepted = followUp?.Invoke(new FollowUpRequest(parent, text, "prf-command:" + command.CommandId.ToString("N"))
                            // After an interrupt, only the user's own input makes the agent go on with the work.
                            { Defer = true, QueueFirst = interrupt, HoldNative = true, AsUserInput = interrupt || waiting })
                                ?? JobResult.Fail(JobErrors.DaemonUnhealthy);
                            if (accepted.Error is null)
                            {
                                teams.RecordMemberBefore(server, item.Id, command.TargetAgentName, accepted.Job!.JobId);
                                teams.SetMessageJob(server, item.Id, command.CommandId, accepted.Job!.JobId);
                            }
                            return Task.CompletedTask;
                        }, ct);
                        outcome = accepted;
                        if (outcome.Error is null) { onAccepted(); }
                    }
                    if (outcome.Error is JobErrors.QueueFull or JobErrors.StorageBusy or JobErrors.StorageUnavailable or JobErrors.DaemonUnhealthy or JobErrors.ParentNotReady)
                    {
                        if (outcome.Error == JobErrors.QueueFull) { queueRefused.Add(command.CommandId); }
                        RefreshMessage(item, command.CommandId);
                        continue;
                    }
                    receipt = new(outcome.Error is null, outcome.Error);
                }
                else { receipt = new(false, "member_not_found"); }
                teams.RecordCommand(server, item.Id, command.CommandId, receipt.Accepted, receipt.Reason);
            }
            handled.Add((command.CommandId, receipt, message is not null, replayed));
        }
        // All messages are accepted before any turn is stopped or any state is judged.
        foreach (var (commandId, _, isMessage, replayed) in handled.Where(h => h.IsMessage))
        {
            await TryInterruptAsync(item, commandId, ct);
            // A replayed acknowledgement repeats the stored state.
            if (!replayed) { RefreshMessage(item, commandId); }
        }
        if (handled.Count == 0) { return; }
        var states = handled.Any(h => h.IsMessage) && await client.SupportsMessageInterruptAsync(ct);
        var carried = new List<(Guid CommandId, long Revision)>();
        foreach (var (commandId, receipt, isMessage, _) in handled)
        {
            var ack = new PRFactoryCommandAck(commandId, receipt.Accepted, receipt.Reason);
            if (isMessage && states && teams.Message(server, item.Id, commandId) is { } row
                && (!receipt.Accepted || !row.Final))
            {
                if (receipt.Accepted) { ack = ack with { DeliveryState = row.State, DeliveryReason = row.Reason }; }
                carried.Add((commandId, row.Revision));
            }
            acks.Add(ack);
        }
        await Guard(item.Id, () => client.AckCommandsAsync(item.Id, lease, acks, ct), ct);
        foreach (var (commandId, revision) in carried) { teams.MarkMessageReported(server, item.Id, commandId, revision); }
        foreach (var ack in acks) { teams.RemovePendingCommand(server, item.Id, ack.CommandId); }
    }

    async Task<bool> UploadManagedAsync(PRFactoryWorkItem item, CancellationToken ct)
    {
        var drained = true;
        foreach (var group in teams.ManagedMembers(server, item.Id).GroupBy(m => m.Member))
        {
            // Saved batches go first. New sequence numbers then start above every turn of the member, because a message
            // can be placed before a turn that has already published its state.
            long highest = 0;
            var replayed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in group)
            {
                var saved = teams.StreamPosition(server, item.Id, member.JobId);
                if (saved.Pending is not null)
                {
                    await SendPendingAsync(item, member.Member, member.JobId, saved, ct);
                    replayed.Add(member.JobId);
                }
                highest = Math.Max(highest, saved.Seq);
            }
            foreach (var member in group)
            {
                var job = getJob(member.JobId)!;
                var position = teams.StreamPosition(server, item.Id, job.JobId);
                // A turn sends one batch in a tick.
                if (!replayed.Contains(job.JobId))
                {
                    var output = jobLogs?.Read(job.JobId, position.Offset, 8192);
                    var seq = Math.Max(highest, position.Seq);
                    var lines = new List<PRFactoryStreamLine>();
                    void Add(string text, string kind)
                    {
                        for (int i = 0, length; i < text.Length; i += length)
                        {
                            length = PartLength(text, i, 2048);
                            lines.Add(new(member.Member, ++seq, DateTimeOffset.UtcNow, "Record", text.Substring(i, length), kind));
                        }
                    }
                    if (output?.Text is { Length: > 0 } text) { Add(text, "job-output"); }
                    // Publish terminal status/result only after the final output page.
                    var caughtUp = output is null || output.NextOffset >= output.EndOffset;
                    var final = job.Status is JobStatus.Completed or JobStatus.Failed or JobStatus.Cancelled;
                    // A live turn has only provisional text, such as an account limit. Progress in it would cut the final result.
                    // An older version also counted that text. It left a final result only after full pages of 8192.
                    var resultOffset = position.ResultFinal || (final && position.ResultOffset % 8192 == 0) ? position.ResultOffset : 0;
                    if (resultOffset != position.ResultOffset)
                    {
                        position = position with { ResultOffset = resultOffset };
                        teams.SaveStreamPosition(server, item.Id, job.JobId, position);
                    }
                    // Once the final status is published the result is complete; a longer clean text must not send its end again.
                    if (caughtUp && final && position.Status != job.Status && job.ResultText is { } stored)
                    {
                        // Cleaned before it is divided; the stored result stays as the agent gave it.
                        var result = OutputText.CleanText(stored);
                        if (resultOffset < result.Length)
                        {
                            var count = PartLength(result, resultOffset, 8192);
                            Add(result.Substring(resultOffset, count), "job-result");
                            resultOffset += count;
                            caughtUp = resultOffset == result.Length;
                        }
                    }
                    if (caughtUp && position.Status != job.Status)
                    {
                        Add(job.Status + (job.ReasonCode is null ? "" : ": " + job.ReasonCode), "job-status");
                    }
                    if (lines.Count > 0)
                    {
                        var interrupted = job is { Status: JobStatus.Cancelled, ReasonCode: "interrupted" }
                            && teams.AllMessages(server, item.Id).Any(m => m.InterruptedJob == job.JobId)
                            && await client.SupportsMessageInterruptAsync(ct);
                        var state = job.Status switch
                        {
                            JobStatus.Cancelled when interrupted => "Interrupted",
                            JobStatus.Completed => "Done",
                            JobStatus.Cancelled => "Killed",
                            JobStatus.Failed => "Failed",
                            JobStatus.Running => "Running",
                            JobStatus.NeedsReconciliation => "Waiting",
                            _ => "Starting"
                        };
                        var batch = new PRFactoryStreamBatch(item.LeaseToken, $"managed:{job.JobId}:{seq}",
                            [new("member", item.Id.ToString("D"), member.Member, job.Backend, state, item.RepositoryId, member.Member == "lead" ? null : "lead")], lines);
                        position = new(output?.NextOffset ?? position.Offset, seq, caughtUp ? job.Status : position.Status,
                            JsonSerializer.Serialize(batch, PRFactoryWorkItemJson.Default.PRFactoryStreamBatch), resultOffset, final);
                        // Persist exact bytes and positions before HTTP; a lost response replays the same batch.
                        teams.SaveStreamPosition(server, item.Id, job.JobId, position);
                    }
                    if (!caughtUp) { drained = false; }
                }
                if (position.Pending is not null)
                {
                    position = await SendPendingAsync(item, member.Member, job.JobId, position, ct);
                }
                highest = Math.Max(highest, position.Seq);
                if (position.Status != job.Status || jobLogs?.Read(job.JobId, position.Offset, 1) is { Text.Length: > 0 }) { drained = false; break; }
                // A deferred turn must not allocate sequence numbers ahead of its still-running parent.
                if (job.Status is JobStatus.Queued or JobStatus.Running or JobStatus.NeedsReconciliation) { break; }
            }
        }
        return drained;
    }

    /// <summary>At most <paramref name="max"/> characters from <paramref name="start"/>, without half of a surrogate pair.</summary>
    static int PartLength(string text, int start, int max)
    {
        var length = Math.Min(max, text.Length - start);
        return start + length < text.Length && char.IsHighSurrogate(text[start + length - 1]) ? length - 1 : length;
    }

    async Task<PRFactoryStreamPosition> SendPendingAsync(PRFactoryWorkItem item, string member, string jobId,
        PRFactoryStreamPosition position, CancellationToken ct)
    {
        var batch = JsonSerializer.Deserialize(position.Pending!, PRFactoryWorkItemJson.Default.PRFactoryStreamBatch)!;
        PRFactoryStreamResponse response = null!;
        await Guard(item.Id, async () => response = await client.UploadStreamAsync(item.Id, batch, ct), ct);
        if (!response.AcceptedThroughSeq.TryGetValue(member, out var accepted) || accepted < position.Seq)
        {
            throw new HttpRequestException("PRFactory did not acknowledge managed output");
        }
        position = position with { Pending = null };
        teams.SaveStreamPosition(server, item.Id, jobId, position);
        return position;
    }
}
