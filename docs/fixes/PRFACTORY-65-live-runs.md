# PRFACTORY-65: live runs (2026-12-28)

Real agents in Herdr on Linux. The branch commit under test is `7da8e587`. The
baseline is its parent `718d5c4d`, which does not have the fix.

| Item | Version |
| --- | --- |
| Claude Code | 2.1.358, model `sonnet`, effort `medium` |
| codex-cli | 0.180.0, model `gpt-6-luna`, effort `medium` |
| Herdr | 0.9.5 |
| Linux kernel | 7.3.10-6-omarchy |

## Setup of M01 and M03

- Binary: `dotnet publish -c Release` (Native AOT) of each commit.
- Daemon: a full `atf daemon` with its own state directory, in `herdr` mode.
- Server: a local HTTPS stub around the test `ChainServer`, with a private CA
  (`--ca-file`). Each run had a temporary repository with a bare remote.

**Limit:** the server was not PRFactory. Nobody looked at the real ticket page.
"Final state" below is what the daemon sent to the stub.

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

- The real PRFactory ticket page, and thus the page view of `Waiting`.
- M02 and M04.
- Headless mode, Windows and macOS.
