# PRFACTORY-99: Why Herdr shows `done` for an agent that waits

**Herdr sets the status, from its own rules for the Claude Code screen.** ATF does
not set it: ATF reads the status with `herdr agent get` and has no call that sets
one. The documented Herdr commands did not correct it on the test machine. Before
you stop an agent, use `waiting` in the ATF job.

## Versions

| Item | Value |
|---|---|
| Herdr | 0.9.5 |
| Claude Code | 2.1.358 |
| ATF command on `PATH` | 0.2.21 |
| Herdr integration for Claude Code | Version 8 (Herdr reports it as outdated; the current version is 11) |
| Herdr detection rules for Claude Code | 2026.10.11.1 |

## Reproduction with uncommitted work and running tests (2026-12-29)

One ATF job (Claude Code, model `haiku`, Herdr mode) worked in a temporary Git
repository. It changed a tracked file and did not commit it. It started a test
script (`sleep 180`) as a background command and ended its turn.

State at 20:17:00 UTC:

| Source | Status |
|---|---|
| `git status --short` | ` M app.txt` |
| Processes | `/bin/sh ./run-tests.sh` and `sleep 180` were live |
| ATF `get_job` | `status: running`, `reason_code: waiting_background_task`, `waiting: background_task`, `agent_live: true` |
| `herdr agent get` | `agent_status: done` |
| `herdr agent explain` | see below |
| Claude Code screen | `✻ Cooked for 6s · done 21:16 · 1 shell still running` and an empty prompt |

```text
agent: claude
state: idle
manifest: .../herdr/agent-detection/remote/claude.toml 2026.10.11.1
rule: live_prompt_box (region=prompt_box_body priority=950)
evidence: "❯\n"
```

After the task ended (read at 20:19:57 UTC and later), ATF showed
`status: completed` with the result `DONE. The test command finished with exit
code 0.` Herdr still showed `done`, and `app.txt` was still not committed. Thus
the Herdr status is the same for an agent that waits and for an agent that
finished. The test agent was then stopped with `stop_agent`.

## Earlier reproduction without file changes

The planning step ran a background `sleep 150` in the same setup. At 20:06:56 UTC,
ATF showed `waiting: background_task`, Herdr showed `done`, and
`herdr agent explain` showed the same state and rule.

## Cause

1. Claude Code ends its turn and shows an empty prompt. Its screen says that one
   shell still runs.
2. The Herdr rules for Claude Code have a `working` rule for background agents and
   one for background MCP tasks. They have no such rule for a background shell.
   The rule `live_prompt_box` matches and gives `idle`.
3. Herdr shows `idle` as `done` when no person has seen the tab after the change
   (Herdr function `pane_agent_status`).
4. Herdr does this on purpose. Its changelog for 0.9.0 says: "An idle prompt with
   only a background shell running no longer stays working."

## Test of the documented Herdr commands

Each command ran on the test pane during a wait and returned exit code 0.

| Command | Result |
|---|---|
| `herdr pane report-agent <pane> --source atf --agent claude --state working` | `agent_status` stays `done` (tested in both runs) |
| The same command with `--agent-session-id <session>` | `agent_status` stays `done` (tested in the earlier run) |
| `herdr pane report-metadata <pane> --source atf --state-label "done=waiting" --ttl-ms 20000` | Adds `state_labels`; `agent_status` stays `done` (tested in both runs) |

The Herdr 0.9.5 source agrees:

- `set_hook_authority_at` ignores the report when a different source owns the
  session. The source `herdr:claude` owned the session.
- `session_ref_from_report` drops the session ID of a source that is not an
  official integration.
- The Herdr document about how to add Herdr support tells other programs not to
  use the prefix `herdr:`. Thus ATF must not report as `herdr:claude`.

The product owner decided that this case is outside ATF. No code changed.

## Limits of the evidence

- The originally reported agent was not available. The finding proves the cause
  for the reproduced case, not for that agent directly.
- Machines without the Herdr integration were not tested. There `report-agent`
  may set `working`, because no other source owns the session.
- Integration version 11 was not tested. Its source also reports the session as
  `herdr:claude`, so the same result is expected.
- Codex and Pi were not tested, because ATF reports this wait only for Claude Code.
- Later Herdr versions can change these rules.

A person can report this finding to the Herdr project.
