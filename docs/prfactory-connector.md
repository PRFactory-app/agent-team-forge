# PRFactory connector

The PRFactory connector lets tasks created and assigned in
[PRFactory](https://app.prfactory.dev) run on your local ATF agent team, with
results posted back to the task. It is opt-in, off by default, and ATF works
fully without it. Decision record: [ADR 0011](adr/0011-prfactory-outbound-polling.md).

**Status:** the ATF side is built (`src/AgentTeamForge.Host/Features/PRFactory/`).
The PRFactory server-side durable ATF acceptance is merged
(PRFactory #254).

## Link with `atf login`

`atf login` links this machine to one PRFactory workspace without a copied
token (PRFactory's device link):

1. Run `atf login` (`--url https://your-server` for a self-hosted server, plus
   `--ca-file PEM_FILE` for a private CA; the default is
   `https://app.prfactory.dev`).
2. ATF prints a code and opens the link page. Compare the code on the page with
   the code in the terminal, pick the workspace and select **Link**. With
   `--no-browser`, open the printed address yourself.
3. ATF prints `Linked to <workspace> as <person>.` If you did not approve that
   link, revoke the machine in PRFactory under **Connections → Workers**.

The worker token is written only to the owner-private token file, never to the
command line or a log. It covers every repository of the workspace, so the
daemon serves repo-less work at once. To map local checkouts, run
`atf prfactory connect --repo ID=DIR`: it reuses the linked credential for the
same server and does not ask for a token. A machine that is connected to
another server is not relinked; run `atf prfactory disconnect` first. When the
server rejects the token (revoked), run `atf login` again.

## Connect

1. In PRFactory settings, create a repository-scoped **worker** token (not an
   MCP token).
2. Map each PRFactory repository ID to a local checkout and supply the token (it is never accepted as an
   argument). In a terminal, `atf` prompts `PRFactory worker token:` and reads it without echo: paste the token
   when prompted, or pipe it on stdin:

   ```sh
   printf '%s\n' "$PRFACTORY_WORKER_TOKEN" | atf prfactory connect \
     --url https://app.prfactory.dev \
     --repo REPOSITORY_ID=/path/to/checkout
   ```

   Repeat `--repo` for more repositories. Add
   `--external REPOSITORY_ID:MEMBER_NAME` for recipe members that are
   interactive Desktop sessions (see below).
   For a server whose certificate comes from a private CA, add
   `--ca-file /path/to/ca.pem` (PEM, one or more certificates). The absolute
   path is stored in the settings, so it survives a daemon autostarted by a
   client bridge (unlike `SSL_CERT_FILE` in the environment). The CA is trusted
   in addition to the system store; name mismatches and expired certificates
   are still rejected. If the file is missing or unreadable when the daemon
   starts, it logs once and the connector stays stopped (no insecure fallback).
   A new `connect` to the same server changes only what you give again: other
   repository mappings, external members and options stay. An `--external` option
   replaces the members of that repository. To remove a mapping or the CA
   file, run `atf prfactory disconnect` and connect again.
3. `atf prfactory status` shows the URL, the CA file, mappings, pending join prompts and
   whether the machine is connected to PRFactory now
   (see [Check the connection](#check-the-connection)). It also lists every fenced work item, with its
   release command, including items of a server that is not connected (with that
   server's address, and without the fence reason), also when PRFactory is
   disabled. The running daemon answers this list from its database; if it cannot
   (for example when the daemon is not running), `status` says so. The list does
   not change the exit code. `atf prfactory disconnect` removes the settings and token, and keeps
   the [machine identity](#machine-identity).
4. A work item the connector fenced (`reconciliation needed` in the status
   output) is never re-claimed on its own. `atf prfactory release WORK_ITEM_ID`
   forgets that team, so the next poll can claim the item afresh. It finds the
   item of any server, also when none is connected, and names the server. ATF
   finishes the stop of a fenced item's agents and external members only while it
   is connected to that item's server; until then such an item cannot be released.
   Release works while
   the daemon runs (one database transaction; a late authority write for the
   released item is ignored) and refuses an unfenced or unknown team. It also
   refuses until the daemon has acknowledged the stop of every agent and
   retained session, and while a job is `needs_reconciliation` or an external
   member is still open (the message says what to do). Pending commands for the
   item are discarded; a re-claim starts fresh member jobs and gets a fresh workspace (the workspace
   records are forgotten; the old one stays on disk). Worktrees, artefacts, jobs
   and logs are kept. It does not call PRFactory: also release the acceptance there
   (`POST /api/work-items/{id}/atf-acceptance/release`), otherwise the server
   still answers `accepted` for the old job.

Settings and token are stored owner-only in the state directory. The local IPC
credential is never sent to the server.

For a **tenant-wide worker token**, add `--token-scope tenant-wide`. This enables
repo-less intake by default; `--repo-less false` disables it. Repository-scoped
tokens and existing configurations never poll repo-less work. The worker API
does not expose token scope, so the setting records the scope chosen when the
token was created; the server still enforces that scope. A tenant-wide connection
can omit `--repo` entirely for scratch-only work. With mappings, the connector
polls mapped repositories and separately sends an empty repository list for
repo-less work, filtering that response to null repository IDs.

Null or omitted repository IDs use TeamWorkspace's private scratch directory,
retained across follow-ups and restarts. They never run Git preparation,
plan-basis discovery or publication and complete with null branch/SHA. Text
artefacts, human questions, cancellation and attachments work in scratch too.

## Check the connection

```
atf prfactory status [--wait-seconds SECONDS] [--state-dir DIR]
```

The command tells if this machine is connected to PRFactory now. It reads the result of the latest registration or
heartbeat from the running daemon. It does not contact PRFactory and it does not start the daemon.

| Exit code | Meaning |
|---|---|
| 0 | The daemon runs, and PRFactory accepted this machine recently. |
| 1 | Each other connection state. One line on stderr gives the reason. |
| 64 | An argument is wrong. |
| 78 | ATF refuses the state directory, or the settings are invalid. |

A machine without a connection or with a rejected token no longer gives 0. The line for a rejected token is on stderr.

"Recently" means that PRFactory accepted the latest registration or heartbeat, and its age is at most two heartbeat
intervals. The limit is never less than 3 minutes. A failed latest attempt gives 1, also when an earlier one is in the
limit. An earlier result does not count after a daemon restart, `atf login` or `atf prfactory connect`.

`--wait-seconds` waits for the connection. It takes a whole number, 0 or more; the default 0 checks one time. The command
ends as soon as the machine is connected. It also ends at once for a problem that a wait cannot correct: no connection to
a workspace, a rejected token or a daemon that is older than the command. A call can take up to 10 seconds more than the
wait time.

The private join prompts go to stdout. A script that saves its output must use `>/dev/null`:

```sh
atf start
atf prfactory status --wait-seconds 120 >/dev/null || { echo 'the machine is not online in PRFactory' >&2; exit 1; }
```

## Machine identity

PRFactory knows this installation (one ATF state directory) by a fingerprint
saved in `prfactory-machine.json` there. The host name is only the name that
people see. A changed host name keeps the same machine and its pins; PRFactory
shows the new name after the next registration, for example when the daemon
restarts. Two state directories are two machines.

The first `atf login` or `atf prfactory connect` creates the identity. A later
connection and `atf prfactory disconnect` keep it.

- **Machine images and copies.** Make the image or copy **before** `atf login`
  or `atf prfactory connect`. A copy made after the connection has the same
  identity and the same token, and PRFactory sees one machine.
- **Upgrading a connected installation.** Start the new version once
  **before** the host name changes. Its identity becomes the `host name:user
  name` that the older version sent. If the name changes first, PRFactory can
  show a new machine.
- **Damaged or unreadable identity.** The machine is not registered, and
  `atf prfactory status` shows the file and the correction. Restore the file
  from a backup, or correct its permissions. Only if that is not possible: run
  `atf prfactory disconnect`, delete the file, and connect again. That makes a
  new machine in PRFactory, and the pins stay on the old machine. ATF never
  deletes or replaces the file itself.

## How it works

The daemon talks to PRFactory only by **outbound HTTPS polling**, reusing the
protocol of PRFactory's own local worker: register the machine, heartbeat,
poll, claim, report progress, upload artifacts, complete or fail. There is no
inbound listener, tunnel or public MCP endpoint. A rejected token stops remote
intake; local jobs continue.

- **Claim → jobs.** A claimed work item is stored in `prfactory_teams` and
  acknowledged to the server (`atf-acceptance`) before dispatch. The recipe's
  lead and members become ordinary ATF jobs in an owned team workspace (see
  below), in the launch mode chosen at setup. Each member submission is keyed by server, work
  item, member and turn (`prfactory_members`), so a repeated claim never
  starts a second job. A work item may span several mapped
  repositories (`multi-repo-v1`); an unmapped secondary repository fails the phase.
- **Commands.** The daemon drains pending server commands. `SendMessage`
  becomes a `follow_up` for a managed member, or a message to an external
  member. `KillAgent` explicitly cancels and closes a managed member's owned
  session, including running native turns and pending interrupts; acknowledgement
  uses the same verified logical stop as `stop_agent`, including deferred pane
  cleanup by the sweep. The existing result does not distinguish deferred close.
  It uses the internal close workflow rather
  than public per-turn `stop_job`. It otherwise closes the external team
  for that work item (which revokes membership without killing the user's
  session). Command IDs are deduplicated (`prfactory_command_receipts`).
  A `SendMessage` with `interrupt` stops the running turn; see *Message
  interrupt* below.
- **Output.** Job status, results and logs are uploaded through PRFactory's
  agent-stream endpoint with persisted positions. Artifacts are uploaded before
  completion. Managed uploads persist the exact pending batch before HTTP, so
  a lost acknowledgement or daemon restart replays the same sequence numbers.
  A saved batch is sent before new batches of the same member. New sequence
  numbers start above every turn of that member.
- **Writable work.** See *Workspaces and publication* below. Completion reports
  only a pushed, verified public branch and HEAD; other phases omit them.
- **Wake** stays local: ATF's commit-then-notice mechanism
  ([ADR 0005](adr/0005-native-wake.md)). PRFactory only receives persisted
  events.

## External recipe members

A recipe member mapped with `--external` is a person's own interactive session
(for example Codex Desktop) rather than an ATF-launched agent.

- The daemon creates an external team for the work item and issues a join
  ticket for that member name. The name must match the recipe.
- The ticket is a bearer secret and the agent stream is visible to everyone in
  the tenant who can open the work item, so the stream only shows a "waiting
  to join" notice. `atf prfactory status` prints the join prompt; the
  participant pastes it into `join_team` in their session.
- A ticket expires after two hours. If it expires unused, the daemon issues a
  new one on the next tick.
- A `SendMessage` to a member who has not joined stays unacknowledged until
  they join; one to a member who has left is rejected with `member_left`.
  Drained commands are retained locally until acknowledged. If `KillAgent`
  revokes an unjoined member, its waiting messages are rejected with
  `member_closed` before the work item finishes.
  Member replies are uploaded to the agent stream from a persisted cursor.

## Antigravity (`antigravity-v1`)

Every poll sends `capabilities=antigravity-v1`. PRFactory gives an item that
names Antigravity only to a worker that sends this token.

- **Model.** The item has a family (`hydrogen`, `helium` or `neon`) and an
  effort. A blank effort is High. ATF runs `agy models` and starts `agy` with
  the slug for that pair, for example `gemini-4-hydrogen-high`. If several
  versions match, ATF uses the highest version.
- **Refusal.** If no slug matches, the step fails before an agent turn starts.
  The text names the available slugs, or the error of `agy models`. ATF never
  selects another effort.
- **Failure.** The step shows `agent_login_required` or `antigravity_error` and
  the CLI's own text.
- **Limits.** Antigravity runs headless with full access, also beside Herdr
  panes. It has no ATF tools and no follow-ups, so it cannot lead a team with
  managed members in a writable repository.

## Base branch (`base-branch-v1`)

Registration and every poll send `base-branch-v1`. PRFactory gives an item that
has a base branch only to a worker that sends this token.

- **Order.** For the primary repository, ATF uses the recorded base snapshot,
  then the item's `baseBranch`, then the mapping's `baseBranch`, then remote HEAD.
  Secondary repositories do not use the item's value.
- **Missing branch.** If the remote has no branch with the item's `baseBranch`,
  the step fails and the text names the branch.

## Message interrupt (`message-interrupt-v1`)

A message from the ticket page can stop the running turn and start as the next
turn in the same session. File changes of the stopped turn are kept. ATF adds a
fixed instruction after the person's text: follow the message, then finish the
original task. An interrupting message goes first. Other messages keep their
order. A message that answers a question ignores `interrupt`.

After an interrupt, Claude Code goes on with stopped work only when the user
writes. Thus ATF types an interrupting message into the agent's session as user
input. It does not use Claude's message socket. The same applies to each message
to a step that waits.

A step waits if a message interrupted one of its turns, all turns ended, and a
writable checkout of the lead or of a member has uncommitted changes. ATF then
does not merge, publish or fail the step. It sends the member state `Waiting`
(batch ID `uncommitted:{jobId}`, empty `lines`), and the next message continues
the same session. A stop of the lead or of the ticket ends the step as usual. If
a member commits after the merge of the team, the lead gets one more turn to
merge that commit. The step fails if the lead does not merge it.

Registration and every poll send `message-interrupt-v1`. ATF sends the fields
and values marked `[S]` only when `GET /api/worker/capabilities` lists it.

This contract is canonical for ATF and for the PRFactory server. JSON is
camelCase. All new fields are optional, and a null field is omitted.

```text
GET /api/worker/work-items/{id}/agent-commands?leaseToken={guid}
  200 { "commands": [ { "commandId": guid, "kind": "SendMessage",
        "targetAgentName": string, "text": string,
        "interrupt": bool } ] }          // missing or null = false
  "interrupt" is ignored for KillAgent and for a command with "questionId".

POST /api/worker/work-items/{id}/agent-commands/ack
  { "leaseToken": guid, "acks": [ { "commandId": guid, "accepted": bool,
      "reason": string|null,
      "deliveryState": "waiting" | "starting",   // [S], only if accepted
      "deliveryReason": string } ] }             // [S], see reasons

POST /api/worker/work-items/{id}/agent-stream
  { "leaseToken": guid, "batchId": "message:{commandId}:{revision}",
    "events": [ { "kind": "message",             // new kind [S]
        "teamId": string, "agentName": string, "backend": string,
        "repositoryId": guid|null, "spawnedBy": string|null, "state": null,
        "commandId": guid,
        "deliveryState": "waiting"|"starting"|"started"|"notDelivered",
        "deliveryReason": string } ],
    "lines": [] }
  200 { "accepted": true, ... }  An empty acceptedThroughSeq is valid here.
  The last event received wins. started and notDelivered are final.
  The same batchId can arrive more than once, always with the same content.
  A message can return to an earlier state; that event has a new revision.
  An event can arrive before the acknowledgement of its command.

  kind "member", field "state": the value "Interrupted" [S] is for a turn that a
  message interrupted. Without the capability ATF sends "Killed".
```

| Reason | State | Meaning |
| --- | --- | --- |
| `interrupt_unsupported` | `waiting` | The turn cannot be interrupted. The message waits for its end. |
| `interrupt_unconfirmed` | `waiting`, `starting` | The turn is not confirmed as stopped. The agent can still work. |
| `account_limit` | `waiting`, `starting` | The account usage limit blocks new turns. |
| `no_capacity` | `waiting`, `starting` | No other cause explains why no turn started. |
| `member_closed`, `member_left`, `member_not_found`, `follow_up_unsupported`, or another error or job reason code | `notDelivered` (also as `reason` of `accepted: false`) | Show the code as text. |

| Page state | Condition |
| --- | --- |
| Waiting | `waiting` without `interrupt_unsupported`, or no acknowledgement yet. Show a reason as "not yet delivered". |
| Waiting, not interrupted (reason) | `waiting` with `interrupt_unsupported`, or the worker lacks the capability |
| Interrupting | `starting`. With `interrupt_unconfirmed`, also show that the agent can still work. |
| Delivered | `started` |
| Not delivered (reason) | `notDelivered`, or `accepted: false`, or the phase ended before a final state |

The server reports the cases that ATF cannot report: a disconnected worker, a
message to a phase that has ended, and a worker without the capability.

Known limits:

- A headless Claude, Cursor or Droid turn has no early confirmation. The page
  shows "Interrupting" until that turn ends, although the agent works on the
  message. A second interrupt waits for that turn. Interactive agents, headless
  Codex and Pi confirm early.
- The first turn of a headless Claude session cannot be interrupted before its
  transcript exists. The turn keeps running. After 10 seconds the message shows
  `starting` with `interrupt_unconfirmed`.
- ATF records the start and the end of the prompt write of a message turn. If a
  daemon crash occurs before the write starts, ATF queues the turn again one
  time. If the crash occurs during or after the write, and the agent did not
  confirm the prompt, nothing proves the delivery. A completed write is not
  proof, because the agent may not have read it. ATF does not send the message
  again. The message stays `starting`, and the failed turn decides the phase.
- ATF cannot prove that a headless process is gone after a daemon crash on
  Windows. It does not repair an interrupted terminal tab after a restart. The
  message then waits with `interrupt_unconfirmed` until a person stops the agent.
- An external member never shows "Delivered". ATF puts the message in the
  inbox and does not track when it is read.
- A message to an agent with an unanswered question waits for the answer turn.

## Disconnects and restarts

ATF owns accepted work, logs and pending uploads in SQLite and files. Losing
the connection does not cancel jobs. After reconnect or daemon restart,
polling resumes and uploads replay from persisted acknowledgements; an already
mapped job is never resubmitted.

This relies on the server not reassigning accepted ATF work while the machine
is offline. That server-side durable acceptance (tied to machine, work item
and ATF job identity, reconciled idempotently after a lost response) is merged
in PRFactory (#254). If the server revokes authority, ATF keeps
local results but stops publishing them.

The connector advertises worker contract version `1.0.0`, or `1.1.0` when the
server supports `multi-repo-v1`, consistently during registration, polling and
claiming. This is PRFactory's contract level, independent of the ATF product
version.

## Authority and cancellation

Each connected server has one long-lived authority gate (`prfactory_authority`).
Acceptance reads carry the server's disposition (`accepted`, `completed`,
`cancelled`, `revoked`, `reconciliation-needed`; older servers are mapped from
the work-item status and anything unknown becomes reconciliation). Every side
effect — job submit, follow-up, external invite/send, stream/ack upload,
artefact upload, push, completion, failure — is admitted individually and only
while the team is freshly confirmed. The dispatcher launches a queued connector
turn only under that confirmation, so restart, outage or fencing hold new turns.

A cancel, revoke or completion from the server durably fences first, then uses
the explicit cancel-and-close workflow to stop
every owned turn (including deferred follow-ups and retained interactive
sessions) and revokes external members without touching their processes. Stops
retry every tick and after restart until the dispatcher proves the run has
unwound. Reconciliation pauses and quiesces work but keeps polling for a
definitive disposition; fencing is sticky. ATF asks about a fenced item at most
every 5 minutes, counted from the start of the last question. This limit applies
to every fence reason and also after a question that failed. ATF keeps the time
in memory only, so a restart of the daemon permits one immediate question. The
stop of agents does not wait for the limit. If ATF cannot write the server's
answer to its database, it asks one more time on the next tick. Local files are
never deleted. A push that was already admitted cannot be undone; its receipt is
kept and the completion is still refused. A rejected token fences all owned work.

When the server completes, cancels or revokes a fenced item, ATF normally closes
it within 6 minutes of the change. A slow server can take longer.

Known limits of the questions about fenced items:

- A slow answer about one fenced item can delay the connector loop. New claims
  and other teams then wait for that answer or for the HTTP timeout (2 minutes).
- ATF asks about the items one after the other. Several slow answers can thus
  delay a close to more than 6 minutes after the change.
- If a database error stops the fence of a rejected token before it covers all
  items, ATF retries it only while the token stays rejected. After a reconnect
  before that retry, the other items stay without a fence and their agents
  continue.

A fence or deferral caused by a server answer names the HTTP method, path,
status and server error text in the daemon log. `atf prfactory status` shows the
same reason for a fenced item. A 5xx, connection or TLS error never fences: the
item is retried on the next tick, then after 4, 8, 16 and at most 30 seconds.
Items without a first acceptance and work on a legacy lease are retried on
every tick. URL queries, lease tokens and
the worker token are removed from server text.

## Workspaces and publication

Every claim gets an owned checkout set under `<state>/prfactory-workspaces`,
created from the fetched base, never from the user's working copy. The mapping's
`remote` pins origin; a claimed base snapshot pins the base branch and SHA,
otherwise the item's `baseBranch`, the mapping's `baseBranch` or remote HEAD
selects the base, in this order. A claimed
continuation takes its exact recorded commit before a `StartFromBranch` handover.
ProjectInit resumes its existing `init/<KEY>` branch. A handover without an
authoritative start SHA fails visibly. Remote, base, start SHA, internal and
publish branch are recorded before dispatch and reused on restart. Children get separate
checkouts; the commits of the members that completed are merged into the lead
branch in declared order (a [failed member](#a-failed-team-member) is left out; (conflicts fail with the file list, nothing is auto-resolved),
their ticket documents are staged, and the lead gets one finalization turn.

Implementation, CodeReview, writable CustomStep and ProjectInit publish: the
lead must have committed its code (only top-level untracked Markdown/HTML documents
in the ticket artefact folder are excluded; nested files and source files block
publication); the frozen HEAD is pushed without force to the
publish branch (`prfactory/<work-item>` or the server's `PublishBranch`) using
the user's own Git credentials, verified with `ls-remote`, and recorded before
completion. Completion sends that branch/SHA plus a verified `publication`
block so PRFactory can open the PR without a server checkout. Dirty trees and
push failures fail the phase; read-only phases never push.

One day after a phase completes successfully, ATF removes its checkouts if
nothing of value would be lost. A held, failed or cancelled phase keeps them.
The local branches stay. A later follow-up to such a job fails
`worktree_missing`. The full conditions and reason codes are in
[Usage](usage.md#checkouts-of-finished-prfactory-phases).

### Retry after a failed publication

ATF records the finished commit before it contacts the remote. A git failure
carries git's reason (credentials removed, at most 1000 characters). For a
single-repository Implementation item, the failure report also carries
`errorDetails`:

```json
{"kind":"publication-failed","baseBranch":"main","baseSha":"<sha>"}
```

A Retry can then send `publishFromWorkItemId` with the ID of that work item. ATF
pushes the recorded commit to the earlier publish branch without an agent, and
completes the new item with the earlier documents, result and patch. ATF saves
the documents, attachments and result when the push fails, so a later change to
the lead checkout does not change them. If ATF
cannot read an attachment at that time, it still saves the documents and the
result. The Retry then reads the attachments from the earlier lead checkout. If
that checkout is gone and the server accepts attachments, the item fails with the
attachment error. If the
commit is provably gone, the failure carries
`{"kind":"finished-work-missing"}`. A repository that ATF cannot read is an
ordinary failure. If the earlier lead checkout is gone, ATF creates one in
`<state>/prfactory-workspaces/publish-<work-item>/lead`. Without the field, the
item starts as usual.

### When git cannot prepare the workspace

The item fails before an agent starts, and the ticket shows
`workspace preparation failed:` and the reason from git. This applies to the
checkout, the fetch and each remote query of the preparation.

- The text names the team member whose workspace failed. If the item has more
  than one repository, it also names the repository.
- If a workspace from an earlier step or daemon run exists but fails a check,
  the text gives its path and the check. ATF keeps the files.
- If git gives no reason, the text names the git operation and says that it could
  not start or did not finish in time.
- ATF removes credentials: the user information, the query and the fragment of a
  URL, authorization headers, values with a name such as `token` or `password`,
  and known token forms. It can also remove harmless text next to them. Local
  paths stay visible to everyone who can read the ticket.
- The reason has a maximum of 2000 characters. A longer reason keeps its start
  and the final error line, and shows where text was removed.

ATF checks the branch of each checkout before a turn starts and before it takes
over the result of a turn. While an agent works, its checkout can be on a
detached HEAD or on a different branch; ATF then checks only that the branch of
the step still holds its starting commit. A step whose turn ends off its branch
fails. The reason names the checkout, the expected branch, the actual branch or
the detached HEAD, the commit of `HEAD` and, when it differs, the tip of the
expected branch. The checkout and its commits are kept.

### Long paths on Windows

ATF sets `core.longpaths=true` for its own git commands, and for the git commands
of agents that work under `<state>/prfactory-workspaces`. It uses command
arguments and the `GIT_CONFIG_PARAMETERS` variable of the agent process. It does
not write a git configuration file. A Codex `shell_environment_policy` that
removes inherited variables also removes the setting for that agent's git
commands. Other tools than git can still refuse a long path.

## Failure text of a failed step

When an agent run fails, ATF sends PRFactory the error code and, if the backend
gave one, the message of the failure:
`<code>: <message>. Lead job: <id>; worktree: <path>; inspect local job results and logs`.
In a team, a failed lead decides the text; a [failed member](#a-failed-team-member)
never does. Ordinary agent output is
never the cause, and a failure without a message sends the code only.

- ATF removes credentials from the full message before it shortens or sends it:
  URL passwords and queries, authorization headers, bearer tokens, named secrets
  and known key formats. A key with an unknown format and no name stays.
- The text has a maximum of 2000 characters, with the code. `[… N characters
  removed …]` or `[… text removed …]` shows where ATF removed text.
- ATF cleans all agent output, job results and external replies in the agent
  stream with the same rules, also the text of a question to a person. It cleans
  each output line before it writes the line to the job log, for all backends.
- In the job log and the agent stream, a removed URL user name or password shows
  as `[redacted]`. In a JSON line, only the text values with a credential change.
- If ATF cannot clean a text, it shows `[line omitted: could not be cleaned]` or
  `[text omitted: could not be cleaned]` in its place.
- ATF cleans one line at a time. A credential that an agent divides between two
  lines stays. Old job logs are not cleaned again.
- The job in ATF keeps its result and the external replies as the agent gave them.
- A message does not make ATF retry. The `agent_rate_limited` report is separate.

## A failed team member

A managed member whose job ended as failed does not decide the step. The lead
does: a lead that completes with a result delivers it, and a lead that fails, or
ends without a result, fails the step. A step without a required document needs
a final message from the lead (`lead_no_result` otherwise). The lead's final
turn says which members failed.

The delivery names each failed member and its reason, without credentials:

- in the required Markdown document of the step, after the title (the file in
  the branch does not change), or at the end of the final message for a step
  that requires no document (never in a JSON message);
- as a `failed-members` line of the lead on the agent stream, also for HTML and
  JSON documents.

Commits and uncommitted changes of a failed member are not merged. They stay in
its checkout, and the text gives the machine, path and branch.

A member whose agent is gone is different, because it never reported an end and
can have unfinished work. ATF resumes it once; if it cannot continue, the step
fails or is retried. A member that a person stopped also keeps that rule.

## Account limits and backlog

A headless connector turn that reports a usage or spend limit fails with
`agent_rate_limited`; PRFactory receives `/fail` with `shouldRetry=true` and the limit text (including
the reset time) in the details. The server currently ignores `shouldRetry` for ATF-accepted
items, so the phase ends Failed rather than being requeued. The
backend's default account is then blocked for new claims until the reported
reset (one hour when none is reported) while other backends continue. An
interactive turn (Herdr, terminal tabs) keeps its live TUI instead: the limit
blocks the account, and the TUI's later native completion settles the job; its
turn deadline restarts at the reset (at most 24 hours when unknown), so a TUI
that never resumes is still quarantined.
Accepted-but-unfinished teams are capped (10) and polling asks only for free
slots. Only the connected server's teams count; teams of another server use no
slot until that server is connected again. Pruning never removes turns of accepted teams or unresumed parks.
One connection works several work items at once, up to the worker token's
`MaxConcurrentWorkItems` on the server. When the server advertises that cap
(`maxConcurrentWorkItems`/`activeWorkItems` on poll) and it is reached,
intake pauses for that tick and `atf prfactory status` shows the last seen limit;
a 409 at claim also stops claiming for the tick.
New work is polled once per heartbeat, while active teams are served every 2 s.
The time of these ticks counts in the heartbeat interval, and a due heartbeat
goes out before the next tick. One tick that takes longer than the interval
delays the heartbeat until it ends.

## Human questions during a turn

Managed children do not offer `request_human_input` unless their root job has a
working human-wait path. Local jobs have no such path, and PRFactory jobs do not
offer it while the server lacks the `questionId` answer-command wire. A direct
call is rejected with guidance to proceed using best judgement or record open
questions in the artefact. Existing durable question records can still be
resumed and streamed; ATF maps their internal statuses to PRFactory's coarse
lifecycle values.

Registration advertises `authority-disposition-v1`, `remote-publication-v1`,
`workspace-continuity-v1`, `blob-attachments-v1`, `base-wip-v1`, `multi-repo-v1`, `pull-request-v1` and `base-branch-v1`.
Not advertised yet: `human-wait-v1` (needs the server's `questionId` wire), readiness probes,
external-member human waits and `hostingDecisionWrite`.

## Approved mockup

PRFactory can give an approved mockup to a work item. The agent needs no
connection to PRFactory, because ATF downloads the file before the lead starts.

- **Field.** `approvedMockupVersion` (integer or null) in the claim and
  `atf-acceptance` responses. ATF ignores the value of the poll response. The
  first value is saved with the claim and does not change.
- **Route.** `GET /api/worker/work-items/{id}/approved-mockup` with the worker
  token. 200 gives `text/html`. ATF sends no lease token, body or query.
- **File.** `<workspace root>/approved-mockup.html`, outside all checkouts. The
  file appears only when it is complete.
- **Instruction.** The lead and each member get
  `PRFACTORY_MOCKUP_PATH=<absolute path>` after `PRFACTORY_PRIMARY_REPO_PATH`.
  The line is there also when the download failed, so the file can be absent.
- **Failure.** ATF makes two attempts, 60 seconds together at most. A rejected
  token, an empty body or another content type is a failed attempt. ATF logs
  each reason and starts the agent. The ticket page shows one notice:
  `The agent started without the approved mockup: <reason>`.
- **Waiting.** The download runs beside the connector tick, so only its own
  work item waits. After a restart before the lead started, ATF downloads again.
- **Sandbox.** Sandboxed Claude gets one Read rule for this file. Sandboxed
  Codex can already read it. Neither can change it.

## Safety mode (Epic 52, `sandbox-v1`)

`sandbox-v1` means that ATF reads each repository's `safetyMode` and reports
the mode it enforced. It does not mean that every job can run sandboxed. ATF
sends `sandbox-v1` only when `GET /api/worker/capabilities` lists it: in the
machine registration, on every poll and claim, and on every ATF acceptance
request (POST body and GET query) of an item claimed with it.

- **Requested mode.** The job runs Sandboxed when the primary repository or any
  `repositories.secondary[]` entry is `"sandboxed"`. An unknown value counts
  as Sandboxed. A missing value counts as Sandboxed only for a claim made with
  `sandbox-v1`; a server without the contract keeps full access. Every member
  of the team gets the same requested mode.
- **Enforced mode.** The daemon decides per job what it can enforce
  ([ADR 0013](adr/0013-sandboxed-launch-mode.md)). A worker that cannot
  sandbox (interactive launch modes, Pi, Cursor, Droid, Antigravity, macOS and Windows until
  verified, or a failed startup self-test) runs the job with full access.
- **Report.** On acceptance ATF sends `effectiveSafetyMode` (`sandboxed` or
  `fullAccess`) and, for a downgrade, `safetyDowngradeReason`
  (`sandbox_unavailable` or `sandbox_unsupported_backend`). The report is
  decided before any job exists, for the lead and every planned member; one
  member that cannot be sandboxed makes the report `fullAccess`.
- **Refusal.** A claim refused with 409 `sandbox_v1_required` skips only that
  item; other offered items are still claimed in the same tick.
- **Self-test.** At start, a headless daemon on Linux probes the sandbox of the
  installed Codex (`codex sandbox` with ATF's permission profile) and Claude
  (bubblewrap and socat). The probe must block a write in `$HOME` and, for
  Codex, reads of the secret paths. `atf doctor` prints the same result. A
  failed probe downgrades that CLI with `sandbox_unavailable`.

Not covered yet: the sandbox adds only the git directories of the working
directory's own repository as writable roots. The git directories of the other
repositories in a multi-repository workspace are not added, so git commits there
can fail in a Sandboxed job. The network rule (A5) is not set yet.

## Base freshness and WIP handover

ATF discovers `base-wip-v1` through `GET /api/worker/capabilities`. When it is
absent, ATF does not call the legacy WIP, base-conflict or release routes. The
PRFactory server advertises this capability (PRFactory #263).

For a capable server, the daemon fetches the claimed base branch before the
lead's first turn. A clean lead with no commits moves to the new base. A lead
with committed work rebases from the newest commit that it shares with the base.
A lead that already contains the current base starts without a rebase. If the
shared commit is not a descendant of the recorded base, the rebase starts at the
recorded base. A durable original HEAD lets a restart abort and
restore an interrupted rebase. Conflicts stop dispatch, retain files and are
reported with repository-relative paths. ATF checks again after 15 seconds and
then less often, at most every 5 minutes. The repository-result reports the
recorded and current base SHAs and refresh action.

The daemon pushes the committed lead tip to `wip/<machine-slug>/<ticket-key>`
when it changes and at phase end, then records a server-verified receipt.
The push waits while the lead is off its branch, so no commit from a detached
HEAD or a different branch reaches the ticket.
Dirty buffers are never represented by that receipt. A release requires clean
lead and child workspaces, a matching WIP receipt and an explicit server
acknowledgement bound to the acceptance identity. An adopting host verifies
that its requested WIP branch tip equals the exact server-provided SHA before
dispatch. Cleanup of released, inactive worktrees requires both receipts. A
successfully completed phase without a release follows the removal rules in
[Workspaces and publication](#workspaces-and-publication).

### Handover that this machine starts (`atf drain`)

At the time limit of `atf drain`, ATF uses the same WIP publication and release as for a handover that PRFactory
requests. The publication ID ends with `:atf-drain`, and the release reason is `machine-drain`.

The rule for unfinished work is different. A requested handover holds the step while a checkout has uncommitted
changes. A drain stops the turns, commits the changes of the lead and of each member, and merges each member branch
into the lead branch. It keeps the ticket on the machine if this is not safe, for example on a merge conflict, a
nested repository or unfinished work of a nested ATF job.

If the handover fails, the next connector tick continues each stopped turn in its session. ATF reports no failure
for such a turn.

## Conflict resolution and review (`conflict-resolution-v1`)

The worker sends the capability at registration and in the poll only when the
server lists it. PRFactory then offers `ConflictResolution` and
`ConflictReview` items.

- **Start.** The agent starts at the continuation commit of the claim, or of
  `workspaceContinuity` in `contextJson`. ATF first fetches each named commit
  and runs no base check. An invalid task or a missing commit fails the item.
- **Publication.** An agent's resolution publishes only on `prfactory/{workItemId}`.
  `HEAD` must differ from the start commit and contain `baseCommitSha`. A
  `HEAD` at the start commit completes the item without a publication.
- **Publish after an approval.** A `ConflictResolution` item with the task kind
  `conflict-publish` starts no agent. ATF fetches `resolvedCommitSha` and pushes
  it to `publishBranch`. It pushes only when the remote head is `startCommitSha`
  or an ancestor of it, with a lease on the head that it read. If the remote head
  already is the resolved commit, it completes without a push.
- **Result.** The completion carries the full final text. ATF sends no
  artefacts or attachments.
  If the last `conflict-result` block says `outcome: failed`, ATF publishes
  nothing, so that PRFactory shows the reason of the agent.
- **Git without a person.** The jobs of both types get `GIT_EDITOR=true`,
  `GIT_SEQUENCE_EDITOR=true` and rerere off, only in their environment. The git
  commands of the daemon also run without rerere. A rebase that stops in the base
  check counts as a conflict, also when no file is unmerged.
- **Reasons.** A failure reason is made of sentences without a local path, a job
  id or an internal code. The daemon log keeps the technical text.
- **Failures.** ATF does not park, revive, retry or hand over these items, and
  it publishes no WIP branch. It claims an item whose AI is blocked by a usage
  limit, and then reports the failure with `shouldRetry: false`.
- **Slots.** A team that a base conflict stops before it has a job does not
  count against the accepted-team limit. When its conflict is gone, it starts
  also if all slots are in use.

## Phase artefacts

Built-in phases collect top-level Markdown and HTML documents from the latest
lead job's ticket folder. Decomposition additionally collects JSON. Filename
stems determine kinds, including `qa`/`questions` → `qa-po` for TicketRefinement
and `qa-dev` otherwise, and numbered plan/code review reports. Custom steps
upload only their named `ExpectedOutput` as `custom-step`, matching the worker's
custom-step result contract. Child documents are staged for the lead's
finalization turn; the lead chooses the canonical copies in its ticket folder.

The PRD draft prompt asks for JSON in the final message: `prd_markdown` and
`questions`. The connector writes each question to `qa.md` with its type,
recommendation and options, in the format that PRFactory uses for MCP. If the
JSON has questions, they replace a `qa.md` that the agent wrote. If the JSON has
no questions or is not valid, the file of the agent stays. For the PRD, a
`prd.md` that the agent wrote wins.

The Discovery prompts ask for the document in the final message. If the ticket
folder has no file of the kind that the step requires, the connector uploads the
message under the file name that PRFactory expects, for example `research.md`.
For the mockup step it uploads only the HTML, as `mockup.html` with the kind
`discovery-mockup`. An epic mockup uploads no file: its HTML goes in the
completion. A mockup reply without HTML fails the step.

Planning adds `plan-basis.json` with the repository ID, actual branch/HEAD and
tracked paths when Git can report them. As with the worker, an unreadable basis
does not discard the plan; PRFactory retains its approval checks. Built-in
document completions omit CLI result chatter so it cannot overwrite uploaded
reviews or proposals. Custom completions carry the expected file's frozen text.

Before the first upload, SQLite stores the exact request body, including file
contents and lease token. Restarts and lost HTTP responses resend those bytes.
Missing required phase outputs, unsafe paths (including intermediate/file
symlinks), failed jobs and terminal upload rejections go directly to Fail with
a persisted diagnostic. Network errors, HTTP 408/429 and server errors retry;
token rejection and lease fencing retain their existing handling. An execution
failure never depends on a successful artefact upload.

## Token usage

From 0.1.8, each completion of an agent-run work item carries an optional
`usage` object: the backend and model of the lead job, and the input, output,
cache-read and cache-write token figures read from the native session
transcripts of the item's member jobs. PRFactory only records the figures;
the run is paid for by the machine's own claude or codex sign-in, so nothing is
billed. The field names and server-side rules are in PRFactory's
`docs/WORKFLOW.md`, section "Usage report on completion".

A figure ATF cannot read is omitted, never sent as zero: PRFactory treats an
absent figure as unknown. What each backend can report:

| Backend | Input | Output | Cache read | Cache write |
| --- | --- | --- | --- | --- |
| claude | `input_tokens` | `output_tokens` | `cache_read_input_tokens` | `cache_creation_input_tokens` |
| codex | `input_tokens` minus `cached_input_tokens` | `output_tokens` | `cached_input_tokens` | none, always omitted |
| pi | `input` | `output` | `cacheRead` | `cacheWrite` |
| cursor, droid, antigravity | omitted | omitted | omitted | omitted |

Codex figures come from the last cumulative `token_count` event. That Codex
has no cache-write figure, and that its `output_tokens` already include any
reasoning tokens, is read from the transcripts ATF parses, not from Codex's own
documentation (unverified). Claude and pi figures are summed per assistant
message; a figure that any counted message lacks is omitted for the session.

The transcripts are read to the end at completion time, whatever their size.
A single transcript record larger than 8 MiB is not parsed; a claude or pi
session containing one reports every figure as unknown, and a codex session does
so only when no later cumulative `token_count` follows it.
Figures are summed over the distinct sessions of the item's member jobs, so
follow-up turns that resume a session count once. If any member job has no
session or its transcript cannot be read, or the team has an external (joined)
member whose session ATF does not own, every figure is omitted and only the
backend and model are sent, which tells PRFactory the worker reported but could
not read. A team whose members ran different backends reports the lead's backend
and model and the sums over all sessions; cache write is then omitted whenever
any session lacks it (a claude lead with a codex member reports cache write as
unknown). Pull-request items, where no agent ran, send no
`usage` object. Failures (`/fail`) carry no usage.

## Diff and binary attachments

ATF discovers `blob-attachments-v1` through
`GET /api/work-item-blobs/capabilities`. Servers without it receive no blob
uploads. After a writable phase publishes, ATF generates `changes.patch` using
`git diff base...head` from the publication's frozen SHAs. Patches above 10 MiB
are truncated with `IsTruncated` and a binary-change summary. Scratch work
never produces a Git diff.

Agents may put PNG, JPEG, WebP, PDF, TXT, PATCH and DIFF files directly in
`<TicketArtefactFolder>/attachments/`. Unsupported extensions are ignored;
unsafe paths and symlinks fail the phase. Untracked files of these types in
that folder are upload output and do not block publication; tracked edits
still require commits. Each file is limited to 10 MiB and the complete batch,
including the patch, to 50 MiB. Oversized attachments fail visibly before any
blob from the batch is sent.

SQLite freezes the entire batch, including multipart bytes, stable ClientKeys,
machine/job/lease identity, attempt, SHA-256 and media types, before the first
send. Restarts and lost responses replay identical requests even if local files
change. Every upload passes the authority gate and all uploads precede
completion. HTTP 409 and other terminal rejections persist a Fail diagnostic;
transient failures retry. Loss of server capability holds already-frozen pending
uploads instead of completing without them.
