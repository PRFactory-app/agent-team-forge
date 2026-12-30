# PRFACTORY-122 - Remove finished checkouts that contain only build output

## 1. Current state

All paths are relative to the repository root.

**How ATF reads ignored content**

- `WorktreeCleanup.IgnoredEntriesAsync` (`src/AgentTeamForge.Business/Features/Jobs/WorktreeCleanup.cs:179`) runs `git status --porcelain --ignored=matching -z`. A full ignored directory is one entry, and the entry ends with `/`.
- `WorktreeCleanup.Disposable` (`src/AgentTeamForge.Business/Features/Jobs/WorktreeCleanup.cs:15`) is the list of build output names: `bin`, `obj`, `TestResults`, `artifacts`, `evidence`, `node_modules`, `.vs`, `__pycache__`, `.pytest_cache`, `.venv`, `.next`, `.turbo`.

**Where ATF compares an entry with the list**

| Place | Used by | Comparison |
| --- | --- | --- |
| `WorktreeCleanup.NonDisposableIgnoredAsync` (`src/AgentTeamForge.Business/Features/Jobs/WorktreeCleanup.cs:188`, comparison at 196-197) | Job worktrees (`RemoveAsync`, line 69) and the release cleanup (`PRFactoryHandover.CleanupReleasedAsync`, `src/AgentTeamForge.Host/Features/PRFactory/PRFactoryHandover.cs:315`) | Last part of the path. A file with a name in the list also counts as build output. |
| `PhaseWorkspaceCleanup.Files` (`src/AgentTeamForge.Business/Features/Jobs/PhaseWorkspaceCleanup.cs:379`, comparison at 435-436 and 446) | Finished phase checkouts | Last part of the path. The entry must be a directory. ATF adds it to `checkout.Trees`. |
| `PhaseWorkspaceCleanup.Files`, line 441 | Files beside the ticket folder, when Git ignores a parent of that folder | Any parent directory in the list. |
| `SubmoduleCheck` (`src/AgentTeamForge.Business/Features/Jobs/SubmoduleCheck.cs:129`) | Submodules | Last part of the path. Out of scope. |

**The cause, reproduced with Git 2.56.1**

- With `[Dd]ebug/` and no rule for `bin`, Git reports `src/App/bin/Debug/`.
- With `[Dd]ebug/` and `[Bb]in/`, Git reports `src/App/bin/`. ATF accepts this entry today.
- The `.gitignore` of PRFactory has `[Dd]ebug/` and `**/[Bb]in/*`. The second rule ignores the content of `bin`, not `bin` itself. Git then reports `bin/Debug/` and `bin/Release/`. It reports `obj/` as one entry.
- With a separate rule `.env`, Git reports `src/App/bin/.env` as a separate file entry beside `src/App/bin/Debug/`.
- In the current phase workspaces on one computer, the only entries below `bin/` or `obj/` were `bin/Debug/`.

**Other behaviour that the change depends on**

- `checkout.Trees` goes to `Entries` (`src/AgentTeamForge.Business/Features/Jobs/PhaseWorkspaceCleanup.cs:546`). It records each tree as one `DeletingEntry` with its full relative path. A nested path such as `src/App/bin/Debug` works without a change.
- `Files` runs in `Inspect` (line 375), before `BeginRemoval` (line 284). A workspace that an earlier version kept with `ignored_files` thus has no stored removal state from that decision. Each pass examines it again.
- The daily prune and `atf worktrees prune` both use `PhaseWorkspacePrune.RunAsync` (`src/AgentTeamForge.Business/Features/Jobs/PhaseWorkspacePrune.cs:15`). `WorktreesCommand` prints each result as one JSON line.
- `git worktree remove` without `--force` accepts a worktree with ignored files. A test with `bin/Debug/` gave exit code 0. The release cleanup uses this command (`src/AgentTeamForge.Host/Features/PRFactory/PRFactoryHandover.cs:344`).
- `docs/usage.md:592`, `docs/usage.md:624` and `docs/usage.md:670` say that build output does not stop the removal.

## 2. Target data model

There is no change to a schema, a setting, a command, a reason code or a JSON field.

**Decision 1: the rule.** An ignored entry is build output if one of these conditions is true:

1. Its last part is in `Disposable`. This is the rule of today.
2. The entry is a directory (it ends with `/`), and a parent part is exactly `bin` or `obj`.

Add one helper to `WorktreeCleanup`. Both cleanup paths use it:

```csharp
/// <summary>Build output by its name, or a directory below bin or obj: a rule such as "[Dd]ebug/" makes git report bin/Debug/.</summary>
internal static bool IsBuildOutput(string entry)
{
    var parts = entry.TrimEnd('/').Split('/');
    return Disposable.Contains(parts[^1], StringComparer.Ordinal)
        || entry.EndsWith('/') && parts[..^1].Any(part => part is "bin" or "obj");
}
```

**Decision 2: only `bin` and `obj` as parents.** The other names in `Disposable` keep the rule of today. The evidence shows the problem only for `bin/`. Directories such as `evidence/` and `artifacts/` can contain tracked files, and an ignored directory below them can have value.

**Decision 3: a separate file entry stops the removal.** `bin/.env` is not a directory entry, so condition 2 does not apply (AC-7).

**Decision 4: files inside a reported directory.** If Git reports only `bin/Debug/`, ATF does not examine the files in it. ATF removes a file such as `bin/Debug/.env` with the directory. The same is true today for a file in a reported `bin/`.

**Decision 5: the log files of a test run are a known limit.** The product owner selected this. ATF adds no rule for `logs`. A checkout with `src/PRFactory.Web/logs/` stays with the reason `ignored_files`. Of the 159 reported checkouts, 123 have this directory, so this change can release at most 36.

### 2.1 Existing data

No migration and no backfill. The next pass examines each old workspace again and applies the new rule. The stored list of an interrupted removal keeps its format.

### 2.2 API / interface contract

Not applicable. No interface changes.

### 2.3 Ownership / scope predicate

Not applicable. The checks that find the owner of a path do not change. These checks are `Unowned`, `Use` and the root check in `RemoveAsync`.

## 3. Work breakdown

1. **`src/AgentTeamForge.Business/Features/Jobs/WorktreeCleanup.cs`:** Add `IsBuildOutput`. In `NonDisposableIgnoredAsync`, replace the two lines with `last` by `if (!IsBuildOutput(name)) { found.Add(name); }`. Keep the exception for the `.tools` link. This corrects job worktrees and the release cleanup.
2. **`src/AgentTeamForge.Business/Features/Jobs/PhaseWorkspaceCleanup.cs`:** In the loop over `ignored`, replace `last` and `disposable` by `var disposable = WorktreeCleanup.IsBuildOutput(name);`. Do not change the order of the checks, the condition `directory && disposable`, or line 441.
3. **`src/AgentTeamForge.Business/Features/Jobs/SubmoduleCheck.cs`:** Make no change. It must continue to use `Disposable` directly, and not `IsBuildOutput`.
4. **`docs/usage.md`:**
   - In the text about job worktrees, say that a directory that Git reports below `bin` or `obj`, for example `bin/Debug/`, is also build output. Say that a file that Git reports separately, for example `bin/.env`, keeps the worktree.
   - In the text about submodules, say that `bin/Debug/` in a submodule still keeps the checkout.
   - In the section about PRFactory phases, add the known limit: an ignored `logs/` directory, also from a test run, keeps the checkout as `ignored_files`. The user can examine and delete the directory, and the next pass then removes the checkout if all other conditions are true.
5. **Tests:** Add the tests in section 5.

**Edge cases and error paths**

| Ignored entry from Git | Phase checkout | Job worktree and release cleanup |
| --- | --- | --- |
| `src/App/bin/Debug/`, `src/App/obj/Debug/` | Build output | Build output |
| `src/App/bin/`, `src/App/obj/` | Build output, as before | Build output, as before |
| `src/App/bin/.env` | Stays, details name the file | Stays or refuses |
| `Debug/`, `src/Debug/` | Stays | Stays or refuses |
| `scratch/`, `src/Web/logs/`, `appsettings.Local.json` | Stays, details name the entry | Stays or refuses |
| `src/App/Bin/Debug/` (other letter case) | Stays | Stays or refuses |
| `src/mybin/Debug/` (part of a name) | Stays | Stays or refuses |
| `artifacts/Debug/` | Stays (decision 2) | Stays or refuses |
| A regular file with the name `bin` | Stays, as before | Build output, as before |
| `bin/Debug` as a link | Not a directory entry, so it stays | Stays or refuses |
| `bin/Debug/` and `scratch/` together | Stays, details name only `scratch/` | Stays or refuses, details name only `scratch/` |
| `libs/module: bin/Debug/` in a submodule | Stays, as before | Job worktree stays, as before |
| Git gives no answer | `git_unknown`, as before | `git_unknown` or a refusal, as before |

## 4. File change list

**New files**

- `docs/tickets/prfactory-122-remove-finished-checkouts-that-contain-only-build/plan.md` (this plan)

**Modified files**

- `src/AgentTeamForge.Business/Features/Jobs/WorktreeCleanup.cs`
- `src/AgentTeamForge.Business/Features/Jobs/PhaseWorkspaceCleanup.cs`
- `docs/usage.md`
- `tests/AgentTeamForge.Tests/Features/Jobs/WorktreeCleanupTests.cs`
- `tests/AgentTeamForge.Tests/PRFactory/WorkspaceCleanupTests.cs`
- `tests/AgentTeamForge.Tests/PRFactory/BaseWipHandoverTests.cs`
- `tests/AgentTeamForge.Tests/Scenarios/WorkspacePruneScenarios.cs`

**Confirmed as unchanged**

- `src/AgentTeamForge.Business/Features/Jobs/SubmoduleCheck.cs`
- `src/AgentTeamForge.Business/Features/Jobs/PhaseWorkspacePrune.cs`
- `src/AgentTeamForge.Host/Features/PRFactory/PRFactoryHandover.cs` (it gets the new rule from `NonDisposableIgnoredAsync`)
- `src/AgentTeamForge.Host/Features/Jobs/WorktreesCommand.cs`

## 5. Test plan

The tests use real Git. They write the ignore rules `[Dd]ebug/`, `**/[Bb]in/*` and `[Oo]bj/` to `.git/info/exclude` or to a committed `.gitignore`. Each test of a removal has a file in `bin/Debug/` and a file in `obj/`.

**`WorkspaceCleanupTests` (phase checkouts)**

- AC-1: `Build_output_that_git_reports_below_bin_does_not_stop_the_removal`. Use a dry run (`would_remove`) and then a real run (`removed`).
- AC-3, AC-4, AC-7, AC-8: `Ignored_content_that_is_not_build_output_stops_the_removal_and_is_named`. This is a theory. Each row also has `bin/Debug/` and `obj/`, and asserts that `details` has only the expected entry and that the workspace did not change:

  | Row | Expected detail | Criterion |
  | --- | --- | --- |
  | `src/App/appsettings.Local.json` | The file | AC-3 |
  | `src/Debug/out.txt` | `src/Debug/` | AC-4 |
  | `src/App/bin/.env` (with a rule `.env`) | The file | AC-7 |
  | `src/Web/logs/server.log` (with a rule `logs/`) | `src/Web/logs/` | AC-8 |

- Regression: `Build_output_below_bin_in_a_submodule_still_stops_the_removal`. Write the ignore rules to the exclude file of the submodule. Assert `ignored_files` and a detail that starts with the submodule path.

**`WorktreeCleanupTests` (job worktrees)**

- AC-2: `Build_output_that_git_reports_below_bin_does_not_keep_a_job_worktree`.
- AC-3, AC-4, AC-7, AC-8 for the other comparison: `Ignored_content_that_is_not_build_output_keeps_a_job_worktree`. Use the same four rows.

**`BaseWipHandoverTests` (release cleanup)**

- AC-9: `A_released_workspace_with_only_build_output_is_removed`. Use the helper `ReleasedAsync`. Assert that the lead checkout is gone and that no log line has "cleanup refused".
- AC-10: `A_released_workspace_with_an_ignored_file_is_refused_and_stays`. Assert the exact text "Workspace has ignored files; cleanup refused." in the log, and assert that the file stays. The current test `Released_workspace_with_ignored_env_is_retained` asserts only the type of the exception.

**`WorkspacePruneScenarios` (real daemon and command)**

- AC-5: `First_daily_prune_after_the_upgrade_removes_a_workspace_with_only_build_output`. The site has a completed workspace that is two days old and `auto_prune` on. Start the daemon, wait for the log line of the first prune, and assert that the root is gone. An earlier version stores nothing when it keeps a workspace as `ignored_files`, so this state is the same as the state after an upgrade.
- AC-6: `Prune_names_the_unknown_directory_and_not_the_build_output`. Run `atf worktrees prune`. Assert `kept`, `ignored_files` and the details `["scratch/"]` in the output.

During the build, run only these four test classes.

```routing
{ "surface": "Backend", "needsVisualQa": false }
```

## 6. Risks & open questions

- **Permanent removal below `bin` and `obj`.** A repository can have tracked scripts in `bin/` and an ignored directory with value below it, for example `bin/private/`. ATF now removes such a directory with a finished checkout. It also removes `bin/logs/`. This agrees with the rule of today for a reported `bin/`. Decision 2 and decision 3 limit the risk.
- **Limited effect on the reported computer.** Because of decision 5, at least 123 of the 159 checkouts stay. The numbers 159, 123 and 36 come from the ticket, and this plan did not verify them.
- **Many removals in one pass.** The first pass after the upgrade can remove many checkouts. A limit is out of scope. The pass examines one workspace at a time.
- **Other Git versions.** The entries in section 1 come from Git 2.56.1 on Linux. It is an assumption that Git on Windows and macOS reports the same entries. Git uses `/` in this output on all systems.
- **Open questions.** None. Section 2 answers the four open questions of the ticket.
