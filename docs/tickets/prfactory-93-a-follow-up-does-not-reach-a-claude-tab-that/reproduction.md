# PRFACTORY-93: reproduction record

Date of the runs: 2026-12-29.

## Result

- We reproduced the fault class on Linux with a real upgrade from `v0.2.19` to `v0.2.21`.
- The cause in this reproduction: recovery keeps a tab when Herdr says that the agent is idle.
  Delivery also needs the input editor on the screen. A tab in a different permission mode
  passes the first test and fails the second test. ATF then did not send the prompt, but the job
  stayed `running` and waited for a confirmation.
- We did **not** find the exact trigger on the Mac. No run used a Mac, so this record makes no
  claim about macOS.

## Versions

| Part | Version |
| --- | --- |
| Operating system | Linux 7.3.10 (Omarchy), x64 |
| ATF before the upgrade | `v0.2.19` release, linux-x64 |
| ATF after the upgrade (reproduction) | `v0.2.21` release, linux-x64 |
| ATF after the upgrade (check of this change) | Native AOT publish of this branch |
| Herdr | 0.9.5 |
| Claude Code | 2.1.358, model `sonnet` |
| Codex | 0.180.0 |

## Steps

The runs used a temporary `XDG_STATE_HOME`, a temporary Git repository and the Herdr session
`atf-p93`. They used the real `HOME`, so that the agents could sign in. The daemon and the
`default` Herdr session of the owner were not used.

1. Run `atf init --state-dir <state>` with `v0.2.19`. Set the launch mode to `herdr`.
2. Start the daemon and submit a job: `Reply with the single word ALPHA93.`
3. Wait until the job is `completed`. The tab stays open.
4. For the fault: run `herdr --session atf-p93 agent send-keys <pane> shift+tab`. The footer
   changes from "bypass permissions on" to "auto mode on".
5. Stop the daemon. Do not stop Herdr.
6. Start the daemon of the new version. The log says `retained the idle Herdr pane`.
7. Send a follow-up: `Reply with the single word BRAVO93.`
8. Read the job with `atf client get`.

## Results

| Run | New version | Tab | Result |
| --- | --- | --- | --- |
| Ready Claude tab | `v0.2.21` | Same tab | `completed`, `BRAVO93` |
| Claude tab after shift+tab | `v0.2.21` | Same tab, no prompt | `running` with delivery `unconfirmed`, then `needs_reconciliation` / `interactive_delivery_not_confirmed` |
| Ready Claude tab (M2) | this change | Same tab | `completed`, `BRAVO93`, one prompt in the session log |
| Claude tab after shift+tab (M3) | this change | Old tab closed after about 90 seconds, one new tab | Same conversation, `completed`, `BRAVO93`, one prompt in the session log |
| Idle Codex tab, `codex queue` (M4) | this change | Same tab | `completed`, `BRAVO93`, one prompt in the session log |
| Idle Codex tab, prompt over 16 KiB (M4) | this change | Same tab | `completed`, `BRAVO93`, one prompt in the session log |
| Busy Claude tab (M6, step 1) | this change | Same tab, not closed | The task continued, then the follow-up `completed` |

With `v0.2.21`, the daemon log said
`prompt not sent for job <id>: interactive agent not ready before prompt delivery`, with no time.

## Web console (M5)

An isolated state directory had prepared rows. Headless Chromium showed:

- `failed` / `prompt_not_sent` with the label `prompt not sent` and the reason in the result.
- `needs_reconciliation` / `interactive_delivery_not_confirmed` with
  "Delivery could not be confirmed" and "ATF does not send the task again".

The run did not prepare separate rows for login required and close failed. These states use the
same label and show their reason as the result text.

## Not tested

- macOS and Windows.
- A question or a dialog in an open tab, and the "Resume from summary" question (M6, steps 2
  and 3). A managed Claude session had no question tool, so it asked in plain text and ended its
  turn. The automated tests cover the blocked state with a fake Herdr.
