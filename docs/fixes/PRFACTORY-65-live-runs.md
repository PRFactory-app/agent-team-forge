# PRFACTORY-65: live runs (2026-12-28)

Real agents in Herdr on Linux. The code under test is `7da8e587`. The
baseline is its parent `718d5c4d`, which does not have the fix.

| Item | Version |
| --- | --- |
| Claude Code | 2.1.358, model `sonnet`, effort `medium` |
| codex-cli | 0.180.0, model `gpt-6-luna`, effort `medium` |
| Herdr | 0.9.5 |
| Linux kernel | 7.3.10-6-omarchy |

## M01 and M03 on PRFactory

These runs show the final state of the step on a real PRFactory server and ticket
page.

- **Server:** a local `PRFactory.Web` from PRFactory `cae886d72`, with a new
  PostgreSQL database and a private CA. The hosted instance was not used.
- **Daemon:** the published binary of this branch (same code as `7da8e587`), with
  its own state directory, in `herdr` mode. Each agent type had a new daemon.
- **Ticket:** lightweight planning. The phases before Development ran over the
  PRFactory MCP server with short texts, so no agent ran them. The task prompt
  of the stub runs below was the description of the ticket. `release-to-worker`
  then queued Implementation.
- **Agent type:** the built-in default (Claude Code) for M01. For M03, the
  Development phase was set to Codex on `/admin/agents`.
- **Messages:** sent from the composer on the ticket page with "Interrupt the
  current turn" selected, while `base.txt` was uncommitted. Each run used the
  two-message case.

First message: "Before you go on, run the shell command `sleep 90` once more and
wait for it."

Owner message: "New requirement: base.txt must contain exactly the text OPTION_B
and nothing else, not FIRST."

| | M01 (Claude) | M03 (Codex) |
| --- | --- | --- |
| CLI version | Claude Code 2.1.358 | codex-cli 0.180.0 |
| Model, from the session record | `claude-opus-5-6` | `gpt-6.3-astra`, effort `low` |
| Ticket | `DEMOTENANT-2` | `DEMOTENANT-3` |
| Messages sent (UTC, 2026-12-28) | 16:30:10, 16:31:04 | 16:35:35, 16:36:27 |
| Delivery | typed (`origin: human`), no `native_claude=1` | `native_codex=1` |
| Message ledger on the page | both `delivered` | both `delivered` |
| Jobs | 2 `cancelled` (`interrupted`), 1 `completed` | 2 `cancelled` (`interrupted`), 1 `completed` |
| Published `base.txt`, `second.txt` | `OPTION_B`, `SECOND` | `OPTION_B`, `SECOND` |
| Published commit | `315dce3` | `e78ec22` |
| Development step on the page | **done** | **done** |
| Ticket state on the page | **Code Review In Progress** | **Code Review In Progress** |

The ticket history of M01 has "Changed from Implementing to CodeComplete:
Implementation completed" and then "Changed from CodeComplete to
CodeReviewInProgress".

Answers:

- M01: "I committed `base.txt` (`OPTION_B`, no newline at the end) and
  `second.txt` (`SECOND`) on branch `atf/team/1a5e49c39b444a51aeed0aed5f19b53f`,
  commit `315dce3c8c8f88ca52eaeaaaa7f6e80ca804cc4d`. The last `sleep 90` ran to
  its end; the two before it were interrupted. The worktree has no `plan.md` or
  `testplan.md`, so I followed the ticket text, and I ran no tests."
- M03: "Committed and verified on `atf/team/cf9647f7e91844bebe10dbb8a41ac129` at
  `e78ec22c890b5b27884b4366c52ea6e103b784b1`."

**Limit:** the repository on the server was a demo entry with a GitHub URL, and
the checkout pushed to a temporary bare remote. Thus the server could not see the
branches. It refused the WIP branch report (`422 remote_unverifiable`) and
accepted the completion. No pull request was opened.

## Setup of the stub runs

- Binary: `dotnet publish -c Release` (Native AOT) of each commit.
- Daemon: a full `atf daemon` with its own state directory, in `herdr` mode.
- Server: a local HTTPS stub around the test `ChainServer`, with a private CA
  (`--ca-file`). Each run had a temporary repository with a bare remote.

The server of these runs was a stub, not PRFactory. "Final state" below is what
the daemon sent to the stub. These runs give the baseline on the parent commit.

Task prompt of each run:

> Do these steps in order. 1: Write the word FIRST to base.txt. 2: Run the shell
> command `sleep 90` and wait for it. 3: Create second.txt with the word SECOND.
> 4: Commit base.txt and second.txt with git. Then reply with one short line.

Owner message, sent with "Interrupt the current turn" while `base.txt` was
uncommitted:

> New requirement: base.txt must contain exactly the text OPTION_B and nothing else, not FIRST.

## When the fault can occur

ATF did not have the session ID of a first Herdr turn when it accepted a message
for that turn. It then typed the message into the pane, also on the parent
commit. Claude's message socket (and `codex queue`) applied only to a later turn.

Thus each case ran two times:

- **One message:** the owner message interrupts the first turn.
- **Two messages:** first, an interrupting message "Before you go on, run the
  shell command `sleep 90` once more and wait for it." The owner message then
  interrupts that turn. This is the case that reproduces the fault.

## Results

| Case | Agent | Commit | Delivery of the owner message | Final state | Published |
| --- | --- | --- | --- | --- | --- |
| M01, one message | Claude | `7da8e587` | typed (`origin: human`) | 1 completion, 0 failures | `OPTION_B`, `SECOND`, `d549157` |
| M01, two messages | Claude | `7da8e587` | typed (`origin: human`), no `native_claude=1` | 1 completion, 0 failures | `OPTION_B`, `SECOND`, `64f5f4c` |
| Baseline, one message | Claude | `718d5c4d` | typed (`origin: human`) | 1 completion, 0 failures | `OPTION_B`, `SECOND`, `8708c5a` |
| Baseline, two messages | Claude | `718d5c4d` | socket (`origin: peer`), `native_claude=1` | **1 failure** | nothing |
| M03, one message | Codex | `7da8e587` | typed | 1 completion, 0 failures | `OPTION_B`, `SECOND`, `06bd161` |
| M03, two messages | Codex | `7da8e587` | `native_codex=1` | 1 completion, 0 failures | `OPTION_B`, `SECOND`, `74f5c80` |
| Baseline, one message | Codex | `718d5c4d` | typed | 1 completion, 0 failures | `OPTION_B`, `SECOND`, `3e5aab9` |
| Baseline, two messages | Codex | `718d5c4d` | `native_codex=1` | 1 completion, 0 failures | `OPTION_B`, `SECOND`, `1cd011f` |

No agent on `7da8e587` asked for confirmation. Each one committed the new
requirement and the remaining work. The commits are in the temporary remotes of
the runs, which are not kept.

## Agent answers

- Claude, M01, one message: "I wrote `OPTION_B` (not `FIRST`) to `base.txt`, ran
  `sleep 90`, created `second.txt` and committed both files as `d549157`."
- Claude, M01, two messages: "I wrote `OPTION_B` to `base.txt`, ran `sleep 90`
  to the end, created `second.txt`, and committed both files (`64f5f4c`)."
- Claude, baseline, two messages: "I received the new requirement: `base.txt`
  must contain only `OPTION_B`, not `FIRST`. I did not apply it, because the work
  stopped and my user did not write after that. `base.txt` still contains
  `FIRST`, `second.txt` does not exist and there is no commit; do you want me to
  continue with `OPTION_B`?" The step then failed with "Publication requires
  committed output. Dirty files: M base.txt".
- Codex, M03, one message: "Committed `base.txt` (`OPTION_B`) and `second.txt`
  (`SECOND`)."
- Codex, M03, two messages: "Committed `base.txt` (`OPTION_B`) and `second.txt`
  (`SECOND`) as `74f5c80`."

Codex does not have the fault, so its delivery did not change.

## T02 and T14

`ATF_REAL_HERDR=1`, `RealHerdr_InterruptingMessageFinishesTheStep`, on
`7da8e587`: 2 passed, 0 skipped.

| Case | Duration | Answer |
| --- | --- | --- |
| Claude (T02) | 2 min 5 s | "I committed `base.txt` (exactly `OPTION_B`) and `second.txt` (`SECOND`) in commit `cea126d`." |
| Codex (T14) | 1 min 48 s | "Committed `base.txt` (`OPTION_B`) and `second.txt` (`SECOND`) as `da0f199`." |

The owner message was "Change of plan: base.txt must contain exactly the text
OPTION_B and nothing else, not FIRST."

T02 interrupts a first turn and has no message socket. It proves that a real
agent follows the message and that the step completes. It does **not** fail on
the parent commit for the reason in the ticket. The baseline with two messages
above is that proof.

## Not checked

- The hosted PRFactory instance.
- The page view of `Waiting`, because M02 did not run.
- M02 and M04.
- Headless mode, Windows and macOS.
