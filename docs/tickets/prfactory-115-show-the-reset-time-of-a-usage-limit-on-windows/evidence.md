# PRFACTORY-115 - Evidence

A Windows 11 computer, SDK 11.0.100, 2026-12-30.

## Cause

In invariant globalization mode .NET on Windows cannot translate an IANA zone name. Run with a small console program during planning:

| Call on Windows | `InvariantGlobalization` true | false |
|---|---|---|
| `FindSystemTimeZoneById("Europe/Berlin")` | `TimeZoneNotFoundException` | found |
| `FindSystemTimeZoneById("W. Europe Standard Time")` | found | found |
| `ucal_getWindowsTimeZoneID("Europe/Berlin")` in Windows `icu.dll` | `W. Europe Standard Time` | the same |

The published native `atf.exe` of v0.2.26 gave `usage limit reached; reset time unknown` in the check below.

The correction asks Windows' `icu.dll` for the Windows zone name. `InvariantGlobalization` did not change and no package or table was added. On Linux and macOS the lookup is the same call as before.

## Complete path with an isolated daemon

Normal .NET build (not native) of the changed code, own state folder, fake `claude`, interactive `wt` mode. Text: `session limit reached - resets 3am (<zone>)`.

| Zone | Job status, reason | Result |
|---|---|---|
| Europe/Berlin | running, `agent_rate_limited` | `usage limit reached; resets at 2026-12-31T02:00:00.0000000+00:00` |
| Mars/Olympus | running, `agent_rate_limited` | `usage limit reached; reset time unknown` |

## Tests

Each class in its own process. `TEMP` was a folder that only the user can access: the normal `TEMP` of this computer gives other accounts write access, and ATF then correctly refuses a state directory there.

| Class | Total | Passed | Failed | Skipped |
|---|---|---|---|---|
| `InteractiveTranscriptReaderTests` | 145 | 144 | 0 | 1 |
| `FailureTextTests` | 60 | 29 | 0 | 31 |
| `WtInteractiveBackendTests` | 88 | 87 | 0 | 1 |
| `HerdrInteractiveBackendTests` | 94 | 88 | 0 | 6 |
| `JobTimeoutTests` | 13 | 13 | 0 | 0 |
| `ConnectorTests` | 16 | 16 | 0 | 0 |

Two of the Herdr skips existed before (`ATF_REAL_HERDR`). The 31 `FailureTextTests` skips need a POSIX shell script; some of these cases returned silently before.

## Failures in groups B, C, D and the token file test

| Test | Cause | Action |
|---|---|---|
| `ManagedWtLaunchAndResumeCarryPrivateMcpConfig` (Pi) | An npm install starts `node.exe cli.js`; the test skipped one argument | Test corrected |
| The same test (Codex) | The TOML value escapes `\`; the test looked for the raw path | Test corrected |
| `WrapperKeepsPromptAndUsesResumeWithoutExposingItToWt` | The product correctly uses the full path of `codex` | Test corrected |
| `Restart_preserves_...`, `Restart_logs_and_keeps_...` | The Herdr ownership record uses Unix file modes; Herdr mode is refused on Windows | Test skipped |
| `CodexTrustsOnlyTheLaunchDirectoryViaConfigOverride` | Windows does not permit `"` in a folder name; a Windows equivalent test exists | Test skipped |
| `Idle_interrupted_turn_settles_...` | Open product fault, below | Test skipped |
| `Timed_out_claude_turn_keeps_its_upfront_session_id` | The fake `claude` was a bash script | Test corrected |
| `Token_file_is_owner_only_and_unsafe_modes_are_rejected` | Unix file modes; Windows checks the ACL | Test corrected |

## Open product fault

On Windows, a job with status `failed` or `needs_reconciliation` cannot get a follow-up, also when its agent is gone: ATF has no proof on Windows that the processes of a run are gone. A wrong proof could start two agents in one session, so this is too large for this ticket. The conclusion comes from the source and the failed test, not from a run with a real agent. It needs its own ticket.

## Binary size

- Before: `atf.exe` of v0.2.26 is 31,289,856 bytes (zip 13,099,885 bytes).
- After: **open**. This computer has no C++ build tools. The next release gives the number.

## Open until later

- AC-3, native part, and the size after the change: check with the `atf.exe` of the next release.
- No test ran on macOS. On Linux the same six classes passed: 439 passed, 0 failed, 2 skipped (AC-7).
