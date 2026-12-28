# PRFACTORY-75 - evidence (pull request draft)

Use this text in the pull request description. Code under test: commit `3d5e36a5`.

## Result

- The mechanism is confirmed. A held write handle makes the old `FakeCli` fail with "Text file busy".
- The rc2 failures are **not proven** to have this cause. The rc2 log does not contain "Text file busy" or `ETXTBSY`.
- The class runs with the old fixture did **not** reproduce the failure (0 failed runs of 20).
- AC-1 is open. Keep the ticket open until a release candidate passes the `linux-x64` gates on the first attempt.

## The log of the failed v0.2.20-rc2 build (AC-3)

GitHub Actions run `52373013545`, job `linux-x64`. A search for `text file busy|ETXTBSY` gives 0 matches.
The log shows two failed tests (3,018 total, 2 failed):

```text
failed ...PiModelCatalogTests.Failed_or_timed_out_refresh_keeps_the_last_list_everywhere(...) (220ms)
  Expected: ["anthropic/claude-opus-5-6", "openai-codex/gpt-6-luna"]
  Actual:   []
failed ...ModelSelectionTests.Lookup_survives_a_logger_that_throws (2ms)
  Expected: "exited with an error"
  Actual:   "not found or not started"
```

The second failure shows that a script which the test wrote immediately before did not start.
This agrees with the cause, but the log does not show the start error.

## Temporary code for the runs

The runs used a detached worktree with temporary code. That code is not committed.

- `EV_OLD=1`: `FakeCli` uses the old `File.WriteAllText` and `File.SetUnixFileMode` calls.
- `EV_LOAD=1`: a module initializer starts 8 loops in the test process. Each loop starts `/bin/true` and waits.
- `Ev_held_write_handle`: calls `Answer(Rows(Opus, Luna))`, holds a `FileStream` with `FileAccess.Write` on the script, and calls `Warm`.

Machine: Linux 7.3.10, 16 cores, .NET SDK 11.0.100, Release build.

## Old fixture with a held write handle (AC-3)

```text
EV models=0 status=ModelCatalogStatus { State = failed, Message = Pi could not be started: An error occurred trying to start process '/tmp/atf-ev-3seS/atf-39c48d361a/pi' with working directory '<evidence worktree>/tests/AgentTeamForge.Tests/bin/Release/net11.0'. Text file busy }
passed AgentTeamForge.Tests.Features.Jobs.PiModelCatalogTests.Ev_held_write_handle (32ms)
```

## 20 class runs under load (AC-2)

Each run used `--filter-class AgentTeamForge.Tests.Features.Jobs.PiModelCatalogTests` and excluded `Ev_held_write_handle`.

With the load, one class run created 124,744 processes and threads (`/proc/stat`). Without the load it created 6,902.
This comparison used the old fixture.

With the shared support (20 of 20 passed):

```text
new run 1  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 472ms
new run 2  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 18s 103ms
new run 3  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 18s 676ms
new run 4  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 781ms
new run 5  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 409ms
new run 6  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 17s 025ms
new run 7  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 901ms
new run 8  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 528ms
new run 9  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 538ms
new run 10  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 186ms
new run 11  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 744ms
new run 12  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 545ms
new run 13  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 990ms
new run 14  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 840ms
new run 15  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 931ms
new run 16  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 727ms
new run 17  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 472ms
new run 18  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 15s 884ms
new run 19  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 063ms
new run 20  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 15s 769ms
```

Control with the old fixture (20 of 20 passed, 0 failed runs):

```text
old run 1  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 15s 583ms
old run 2  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 15s 410ms
old run 3  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 15s 773ms
old run 4  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 227ms
old run 5  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 17s 351ms
old run 6  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 15s 991ms
old run 7  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 780ms
old run 8  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 128ms
old run 9  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 077ms
old run 10  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 185ms
old run 11  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 423ms
old run 12  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 17s 151ms
old run 13  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 434ms
old run 14  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 15s 815ms
old run 15  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 15s 848ms
old run 16  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 304ms
old run 17  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 15s 983ms
old run 18  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 15s 599ms
old run 19  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 010ms
old run 20  total: 32 failed: 0 succeeded: 32 skipped: 0 duration: 16s 386ms
```

A possible reason is timing: this fixture writes each script one time, in its constructor.
This explanation is an inference and was not measured.
An earlier experiment from the approved plan started each script immediately after the write.
There, 83 of 3,000 direct writes failed with "Text file busy", and 0 of 3,000 writes of the shared support failed.
That experiment was not repeated for this record.

## Linux result of `scripts/verify.sh` (AC-8)

`scripts/verify.sh` ran on the committed code and ended with exit code 0.

```text
== format    format checked 438 files
== test      total: 3020  failed: 0  succeeded: 2979  skipped: 41  duration: 8m 29s 492ms
== publish-aot
== published-smoke  total: 65  failed: 0  succeeded: 65  skipped: 0
== all gates passed
```

The 41 skipped tests are live, load-measurement, macOS and Windows tests. The change adds no skip.
The diff from `169be438` removes no assertion and changes no timeout. It adds no retry.

## Search for scripts that are written and then run (AC-5)

Run the commands from the repository root. The tables list each match that is not on a `FakeExecutable.Write` call.
A match that is script text passed to such a call is not in the tables.

### Search 1: 71 matches

```bash
grep -rnE '#!/' --include=*.cs tests
```

| File (below `tests/AgentTeamForge.Tests/`) | Lines | Reason why it is not a direct write of a test script |
|---|---|---|
| `Features/Jobs/SandboxedWorktreeTests.cs` | 250, 282 | `git-lfs` file that `SandboxedWorktrees.Overrides` only examines. |
| `Features/Processes/NonInteractiveProcessTests.cs` | 58 | Mode 600. The test needs a file that is not executable. |
| `Features/Processes/ToolExecutableTests.cs` | 8, 46, 86 | The test only examines the file. The mise lookup is a delegate, and no process starts. |
| `Features/Setup/InstallScriptTests.cs` | 334 | Archive content. `tar` writes the file that starts. |
| `Features/Wake/CodexQueueExecutableTests.cs` | 88 | `ToolExecutable.Resolve` only examines the wrapper or the `ELF` bytes. |

### Search 2: 19 matches

```bash
grep -rnE 'SetUnixFileMode\(.*UserExecute|UnixCreateMode|chmod' --include=*.cs tests
```

| File (below `tests/AgentTeamForge.Tests/`) | Lines | Reason why it is not a direct write of a test script |
|---|---|---|
| `Features/Jobs/FollowUpJobTests.cs` | 324 | Mode change after the shared support wrote the script (AC-6). |
| `Features/Jobs/ModelSelectionTests.cs` | 161, 170, 196 | Mode change after the shared support wrote the script (AC-6). |
| `Features/Jobs/SandboxedWorktreeTests.cs` | 251, 318 | `git-lfs` file that `SandboxedWorktrees.Overrides` only examines. |
| `Features/Processes/ToolExecutableTests.cs` | 119 | The test only examines the file. The mise lookup is a delegate, and no process starts. |
| `Features/Setup/InstallScriptTests.cs` | 335 | Archive content. `tar` writes the file that starts. |
| `Features/Setup/SetupCommandTests.cs` | 514 | Assertion on a message that contains `chmod`. No file changes. |
| `Features/Wake/CodexQueueExecutableTests.cs` | 89 | `ToolExecutable.Resolve` only examines the wrapper or the `ELF` bytes. |
| `Hosting/StateIntegrityTests.cs` | 82, 108, 128, 129 | Assertion on a message that contains `chmod`. No file changes. |
| `PRFactory/WorkspaceCleanupTests.cs` | 747, 785 | The permission is for a directory. |
| `Scenarios/StateIntegrityScenarios.cs` | 113, 119 | Assertion on a message that contains `chmod`. No file changes. |
| `Support/FakeExecutable.cs` | 21 | The shared support itself. |

### Search 3: 57 matches

```bash
grep -rnE 'File\.Copy\(|File\.Move\(|WriteAllBytes|new FileStream|new StreamWriter|File\.Create|\bcp ' --include=*.cs tests
```

| File (below `tests/AgentTeamForge.Tests/`) | Lines | Reason why it is not a direct write of a test script |
|---|---|---|
| `Features/Agents/Terminals/InteractiveAgentPreflightTests.cs` | 133, 137 | Data file (log, database, configuration, attachment or transcript). It never starts. |
| `Features/Agents/Terminals/WtInteractiveBackendTests.cs` | 345 | Invalid Windows image that the test only validates. It never starts. |
| `Features/Jobs/JobLogsTests.cs` | 101 | Data file (log, database, configuration, attachment or transcript). It never starts. |
| `Features/Jobs/NativeCodexDeliveryTests.cs` | 38, 91, 92 | Data file (log, database, configuration, attachment or transcript). It never starts. |
| `Features/Jobs/PiModelCatalogTests.cs` | 580 | `.body` file. The script reads it with `.`. |
| `Features/Jobs/SandboxedWorktreeTests.cs` | 109, 131, 149, 284 | Symbolic link that the guard only examines. No script is written through it. |
| `Features/Jobs/SandboxedWorktreeTests.cs` | 317 | Copy of `git-lfs` that `Overrides` only examines. |
| `Features/Processes/ToolExecutableTests.cs` | 17, 31, 58, 71, 100, 102 | The test only examines the file. The mise lookup is a delegate, and no process starts. |
| `Features/Setup/InstallScriptTests.cs` | 134, 213, 214, 232, 336, 339, 341 | Archive, checksum or archive content. No copy starts directly. |
| `Features/Setup/LinkedHomeTests.cs` | 29 | Symbolic link for a path check. It writes no script. |
| `Features/Setup/NativeAotScriptTests.cs` | 30, 31 | `bash` gets the copied script as an argument. `global.json` is data. |
| `Features/Setup/SetupCommandTests.cs` | 39 | Symbolic link for a path check. It writes no script. |
| `Features/Wake/CodexQueueExecutableTests.cs` | 91 | `ToolExecutable.Resolve` only examines the wrapper or the `ELF` bytes. |
| `Features/Wake/WakeTests.cs` | 1689, 1691 | Data file (log, database, configuration, attachment or transcript). It never starts. |
| `Hosting/JsonLineCursorTests.cs` | 50 | Data file (log, database, configuration, attachment or transcript). It never starts. |
| `Hosting/LiveFilesTests.cs` | 15 | Data file (log, database, configuration, attachment or transcript). It never starts. |
| `Hosting/PrivateFileReadTests.cs` | 55 | Symbolic link for a path check. It writes no script. |
| `Hosting/PrivateFileReadTests.cs` | 97 | Data file (log, database, configuration, attachment or transcript). It never starts. |
| `Hosting/StateIntegrityTests.cs` | 43, 100, 143, 175, 202 | Data file (log, database, configuration, attachment or transcript). It never starts. |
| `Load/LoadRig.cs` | 43, 45, 48 | Data file (log, database, configuration, attachment or transcript). It never starts. |
| `PRFactory/ArtefactTests.cs` | 184 | Symbolic link for a path check. It writes no script. |
| `PRFactory/AttachmentTests.cs` | 27, 138, 158 | Data file (log, database, configuration, attachment or transcript). It never starts. |
| `PRFactory/AttachmentTests.cs` | 217 | Symbolic link for a path check. It writes no script. |
| `PRFactory/PublishRetryTests.cs` | 435 | Data file (log, database, configuration, attachment or transcript). It never starts. |
| `PRFactory/WorkspaceCleanupTests.cs` | 501, 578 | Data file (log, database, configuration, attachment or transcript). It never starts. |
| `PRFactory/WorkspaceTests.cs` | 465 | Symbolic link for a path check. It writes no script. |
| `Scenarios/StateIntegrityScenarios.cs` | 45 | Data file (log, database, configuration, attachment or transcript). It never starts. |
| `Support/LargeTranscript.cs` | 27 | Data file (log, database, configuration, attachment or transcript). It never starts. |
| `Support/MarkerVisibleExecutable.cs` | 26 | macOS only. Signed copy of a system program, not a script. |

### Search 4: 46 matches

```bash
grep -rnE '"hooks"|sshCommand|GitProgram|filter\.[a-z.-]+(clean|smudge|process)"|textconv|alias\.' --include=*.cs tests
```

| File (below `tests/AgentTeamForge.Tests/`) | Lines | Reason why it is not a direct write of a test script |
|---|---|---|
| `Features/Jobs/BranchPublisherTests.cs` | 366 | Path, Git configuration or call of a helper. The script, if any, goes through `FakeExecutable.Write` (search 5). |
| `Features/Jobs/JobWorktreeTests.cs` | 302, 505, 580, 619, 638, 700, 749 | Path, Git configuration or call of a helper. The script, if any, goes through `FakeExecutable.Write` (search 5). |
| `Features/Jobs/JobWorktreeTests.cs` | 310 | Resets the program path, or names a program that does not exist. |
| `Features/Jobs/SandboxedWorktreeTests.cs` | 35, 49, 232, 233, 336, 470, 471, 507 | Path, Git configuration or call of a helper. The script, if any, goes through `FakeExecutable.Write` (search 5). |
| `Features/Jobs/SandboxedWorktreeTests.cs` | 271, 272 | Text that `SandboxedWorktrees.Overrides` parses. |
| `Features/Jobs/SandboxedWorktreeTests.cs` | 694, 696 | Resets the program path, or names a program that does not exist. |
| `PRFactory/BaseWipHandoverTests.cs` | 104, 227, 267 | Path, Git configuration or call of a helper. The script, if any, goes through `FakeExecutable.Write` (search 5). |
| `PRFactory/HelperConsoleTests.cs` | 100 | Assertion or check of a Git argument. No file is written. |
| `PRFactory/MultiRepositoryTests.cs` | 340, 384 | Path, Git configuration or call of a helper. The script, if any, goes through `FakeExecutable.Write` (search 5). |
| `PRFactory/PublicationChainTests.cs` | 116 | Path, Git configuration or call of a helper. The script, if any, goes through `FakeExecutable.Write` (search 5). |
| `PRFactory/PublicationChainTests.cs` | 160 | Assertion or check of a Git argument. No file is written. |
| `PRFactory/PublishRetryTests.cs` | 29, 33, 472, 612 | Path, Git configuration or call of a helper. The script, if any, goes through `FakeExecutable.Write` (search 5). |
| `PRFactory/WorkspaceFailureTests.cs` | 193, 211, 422, 452 | Path, Git configuration or call of a helper. The script, if any, goes through `FakeExecutable.Write` (search 5). |
| `PRFactory/WorkspaceFailureTests.cs` | 198, 221, 242, 249, 426 | Resets the program path, or names a program that does not exist. |
| `PRFactory/WorkspaceWiringTests.cs` | 41, 43, 71, 73 | Resets the program path, or names a program that does not exist. |

### Search 5: 64 matches in 36 files (the uses of the support)

```bash
grep -rn 'FakeExecutable.Write' --include=*.cs tests
```

`AntigravityBackendTests.cs`, `ClaudeCodeBackendTests.cs`, `CodexExecBackendTests.cs`, `CursorDroidBackendTests.cs`, `PiBackendTests.cs`, `SandboxLaunchTests.cs`, `HerdrTerminalTests.cs`, `MacTabControlTests.cs`, `TabRestartOwnershipTests.cs`, `BranchPublisherTests.cs`, `DispatchJobTests.cs`, `FollowUpJobTests.cs`, `JobTimeoutTests.cs`, `JobWorktreeTests.cs`, `ModelSelectionTests.cs`, `PiModelCatalogTests.cs`, `SandboxedWorktreeTests.cs`, `NonInteractiveProcessTests.cs`, `InstallScriptTests.cs`, `NativeAotScriptTests.cs`, `SetupCommandTests.cs`, `CodexQueueExecutableTests.cs`, `CatalogNoticeTests.cs`, `WebConsoleScenarios.cs`, `AntigravityConnectorTests.cs`, `BaseWipHandoverTests.cs`, `ClaudeEarlyInterruptTests.cs`, `DeliveryTests.cs`, `FailureTextTests.cs`, `MessageInterruptTests.cs`, `MultiRepositoryTests.cs`, `PublicationChainTests.cs`, `PublishRetryTests.cs`, `WorkspaceFailureTests.cs`, `ExternalJoinScenarios.cs`, `FakeExecutableTests.cs`.
