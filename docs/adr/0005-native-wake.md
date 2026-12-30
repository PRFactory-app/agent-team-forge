# 0005. Native session wake, notice-only after commit

Status: accepted

## Context

A lead that polls for results burns turns and tokens. The reference tool's
[PR #70](https://github.com/mikaelliljedahl/agentic-coder-teams-mcp/pull/70)
showed that the host session can be woken natively: Claude Code through its
cross-session channel socket, Codex through `codex queue`, Pi through an
extension.

## Decision

- Native wake is the standard mechanism for supported hosts, not an opt-in.
- The result or message is committed to SQLite first. The wake is a short
  notice ("N jobs finished, M jobs need action; call `list_jobs`/`get_job`")
  that carries no result content and no credentials. A job notice has separate
  counts for finished jobs and for jobs that need action. It can contain the
  status name `needs_reconciliation`, the fixed reason code
  `provider_policy_block` with the number of these jobs, so that the lead
  selects a different backend, and a job revision number. A repeated job notice
  with no newer unread ended job on the same registration says that it is a
  reminder.
- One exception: an accepted follow-up that is blocked by a job with the status
  `needs_reconciliation` gets its own notice. It contains the ID of the
  follow-up, the ID of the blocking job, the reason
  `parent_needs_reconciliation` and the tools `get_job` and `stop_job`. It is
  posted after the block has lasted 15 seconds without a break, at most one
  time for each follow-up, with no reminder.
- A successful wake is not acknowledgment. A job counts as read only when the
  registered lead reads it through the authenticated API.
- Notices are coalesced (two seconds), re-sent for outstanding unread work
  after five minutes, and failed posts back off exponentially up to five
  minutes.
- Claude Code and Codex queue a notice until the current turn ends. After a
  successful external-message notice, the daemon holds newer notices for that
  target until the lead reads at least one message; only the doubling
  reminder posts while the hold is active. Just before a post, the daemon
  checks again that unread messages exist and skips the post if the inbox is
  empty at that check. Reads do not take the routing gate, so this narrows the
  race; it does not close it. A read after the check, during relay delivery,
  or before the host shows a queued notice can still give a notice after the
  inbox is empty.
- Wake registrations carry a generation; a newer registration fences older
  ones. Child processes do not inherit wake credentials.
- Manual `get_job`/`read_messages` is the explicit fallback where native wake
  is unavailable.

## Consequences

- Claude notices are posted by the recipient's own MCP bridge. Direct daemon
  writes can be held as an unidentified peer (observed with Claude 2.1.283).
  Setup also sets `crossSessionInbound: accept` on all platforms, including
  Windows; check/doctor verifies it. No wake hooks are installed.
- Codex may not pass `CODEX_THREAD_ID` to MCP; the lead then calls
  `register_codex_wake` once.
- Pi needs the bundled `extensions/pi-wake` extension.
- Claude channel wake selects Unix sockets on Linux/macOS and local named
  pipes on Windows. Windows/macOS runtime remains untested. Codex and Pi wake
  are cross-platform in code. Codex registration and notice queue receipts
  were verified on Windows with the explicit-registration fix; the lead
  also received the automatic notice after its active turn ended. Pi is verified on Linux.
  Off Linux, the Codex home comes from the bridge's inherited environment,
  so custom `CODEX_HOME` values must be forwarded to the MCP server.
- External Claude members register the host-local channel at join. Sessions
  without exported channel credentials or a recognizable Claude ancestor,
  including Desktop configurations without that mechanism, must use
  `external_read`. Registration never invents a working channel.
