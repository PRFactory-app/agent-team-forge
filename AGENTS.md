# AgentTeamForge — contributor and agent instructions

## Working principles (read first; these override older ceremony elsewhere)

- **Opus plans, Sonnet builds, Codex reviews.** Plans are written by a Claude
  Code worker on model `opus`. Every code change (production code, tests,
  scripts, CI) is written by a Claude Code worker on model `sonnet` (effort
  `medium`, `low` if trivial). Every plan review and code review is done by
  Codex (tier `medium`). Codex does not write the code it reviews and Claude
  does not review its own code. This overrides any older staffing note.
- **KISS, DRY, good enough.** The goal is a tool that runs on Linux within
  hours, not a pile of contracts first. Ship working code, then improve it.
- **Copy the reference model.** The owner's win-agent-teams MCP
  (`/home/mikael/code/github/agentic-coder-teams-mcp`) already works. Reuse its
  proven approaches — spawn/resume CLI invocations, bypass permissions, simple
  session tracking — instead of inventing new protocols.
- **Bypass permissions, minimal operator intervention.** Agents run unattended.
  No human-approval ceremony unless an action is destructive (deleting data,
  killing processes you don't own, publishing). Bypass is the default launch
  mode (`fullAccess`); a job may request `sandboxed` instead
  ([ADR 0013](docs/adr/0013-sandboxed-launch-mode.md)), which Codex and Claude
  enforce on Linux and every other backend or platform runs as full access and
  reports the downgrade. Neither mode relays approvals to a human.
- **Linux first and complete.** Windows/macOS come last and are finished on
  those machines. Never block Linux work on other platforms; just don't claim
  platform support that hasn't been tested there.
- **Plans:** a short slice list is enough. No multi-round plan/contract reviews
  for normal features. Only genuinely risky changes (data loss, security holes)
  get a plan review — one round, more only if a real bug is found.
- **Code review:** one Codex review per slice (tier `medium`), focused on real bugs — not prose, hypothetical edge cases
  or process. Reviewers must not block on "missing contract/owner decision":
  flag it and approve if the code works and is tested.
- **Tests:** a few focused tests on critical behavior (job state, durability,
  cancellation, permissions). No characterization or test-only slices for
  their own sake; no assertions on prose or formatting.
- **Planners and reviewers prefer deleting scope over adding gates.**

## Product direction

- A local .NET daemon owns accepted jobs and coordination; lead agents and
  hosts are clients whose crashes must not lose accepted work.
- Managed agents: Claude Code, Codex and Pi (launch, follow-up, status/result,
  stop, recovery through the same contracts).
- Notifications use native session wake as in the reference
  ([PR #70](https://github.com/mikaelliljedahl/agentic-coder-teams-mcp/pull/70)):
  commit the message first, then a notice-only wake; manual read is fallback.
- SQLite for structured state; files for worktrees, logs and artifacts.
- Launch mode is an explicit setup choice: interactive agent TUIs (Herdr on
  Linux, terminal tabs on Windows/macOS) or headless. Never silently fall back
  to headless. A log-tail tab is not an interactive agent.
- Keep MCP bridges thin. No custom model loop, distributed scheduler or large
  terminal UI. A small operator web console (status, output,
  follow-up, stop; no HTML from agents) on authenticated loopback is in scope.
- Local use needs no external orchestrator; any connector is opt-in.

## Architecture

- Target .NET 11 (`.tools/dotnet11/`, see
  [ADR 0001](docs/adr/0001-dotnet-11-native-aot.md)); measure AOT, don't assume.
- Solution `AgentTeamForge.slnx`, three production projects:
  **AgentTeamForge.Host → AgentTeamForge.Business → AgentTeamForge.DAL**
  (see [docs/architecture.md](docs/architecture.md)). Not Clean Architecture:
  Business uses DAL directly; no repository ports or extra projects.
- Host: CLI, setup, MCP/IPC, composition, daemon lifecycle, web console.
  Business: feature logic and backend/terminal integration. DAL: SQL,
  migrations, persistence. Bridge/client modes don't open the database.
- Organize by feature/vertical slice. No handler/validator/mapper chains per
  operation; add interfaces only for real substitution.
- Retire `AtfSpike`/spike code once its useful parts live in the real solution.

## Team workflow

- A Claude Code orchestrator (Opus) leads and does no hands-on work; it keeps
  up to 14 useful agents busy on small slices, started via the AgentTeamForge MCP
  `submit_job`:
  - Planning/research: backend `claude`, model `opus`.
  - Implementation: backend `claude`, model `sonnet`, effort `medium`
    (`low` if trivial).
  - Review, integration, combined test runs: backend `codex`, tier `medium`.
- One fresh worker per slice, own branch and worktree. Workers report
  `DONE/FAILED`, commit sha and test results to `team-lead` via
  `send_message`; then the orchestrator calls `stop_agent`.
- The Codex integrator merges reviewed slices and runs the build/tests. It may
  fix mechanical conflicts; semantic fixes go to a Claude writer. Never resolve
  a conflict by dropping tests.
- Before merge: build and tests pass; for runtime changes, run the published
  binary once. Report failures honestly.

## Repository discipline

- Runtime code and tests in C#/.NET; minimal shell glue is fine. Other
  languages need owner approval (static HTML/CSS mockups are allowed).
- Documentation in English; conversation may be Swedish.
- Stay within this repository. Don't kill processes you don't own.
- Prefer type inference over explicit return types.
- The document map is in [CONTRIBUTING.md](CONTRIBUTING.md#documentation-map);
  decisions are in [docs/adr](docs/adr/README.md). Planning docs are not
  evidence of working software.

## Versions

- A release goes out when a change is ready and tested. There is no limit on
  how often.
- The last number goes up for each release, also when it has a new feature.
- The middle number goes up only when the goal of that number is reached. The
  next middle number is 0.4.0.
- 0.3.0 reached its goal: ATF runs on a machine with no person at it.
- Goal of 0.4.0: ATF is safe on a computer where a person also works. The goal
  is reached when all of these conditions are true:
  1. A job that must run in the sandbox runs in it, or it does not start. This
     is true on Linux, on Windows and on a Mac.
  2. A stop of an agent ends all programs that the agent started, on all three
     systems.
  3. One command upgrades ATF, makes a backup first and can go back to the
     previous version.
  4. A released version did a real ticket in the sandbox on each of the three
     systems.
- If one or more conditions are not true, the goal is not reached. The release
  stays in 0.3.x.
- When all four conditions are true, the next release is 0.4.0. The same change
  writes the goal of 0.5.0 in this section.
- 1.0.0: the commands, the settings and the upgrade path become a promise to
  users. The product owner decides.
