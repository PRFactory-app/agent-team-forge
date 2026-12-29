# AgentTeamForge

**Let your lead coding agent hand work to a team of Claude Code, Codex, Pi,
Cursor and Droid agents — and keep that work alive when things crash.**

AgentTeamForge (`atf`) is a small local daemon. Your lead agent gives it jobs
over MCP; it runs the agents, remembers every job, and tells the lead when
results are ready. Close the lead, lose the terminal or restart your
session — the team keeps working. Watch the agents live in Herdr or terminal
tabs, or in a small web console.

## Watch the 90-second intro

https://github.com/user-attachments/assets/d80740ff-4354-414d-9f49-ef16c5bbfbd1

See the lead start an agent in Herdr and get its result back.

**Free forever.** [PRFactory](https://prfactory.dev) is the optional companion for teams: tickets, shared workflows and status per acceptance criterion. Try it free with 5 tickets a month; a paid plan covers real projects.

![AgentTeamForge web console: one lead session with its agents running, queued, finished and needing attention](docs/images/web-console.png)

## Quickstart

**1. Install** the [latest release](https://github.com/PRFactory-app/agent-team-forge/releases):

```sh
curl -fsSL https://github.com/PRFactory-app/agent-team-forge/releases/latest/download/install.sh | sh
```

Windows PowerShell 5.1 or newer (Windows x64):

```powershell
irm https://github.com/PRFactory-app/agent-team-forge/releases/latest/download/install.ps1 | iex
```

**2. Set up.** Choose visible agents (Herdr) or background agents (headless):

```sh
~/.local/bin/atf setup --mode herdr      # or: --mode headless
```

On Windows, open a new PowerShell window and run `atf setup --mode wt`.

This connects `atf` to the Claude Code, Codex and Pi clients you have installed.
Reload them afterwards. `atf doctor` checks everything.

**3. Hand out work.** In your lead session, just ask — for example
*"use agentteamforge to have Codex review this branch while Claude writes the
tests"* — or call the tools directly:

```text
submit_job(backend="codex", instruction="Review this branch for bugs", idempotency_key="review-1")
```

The lead is notified when the job finishes. Run `atf web --open` to watch the
team. More in the [usage guide](docs/usage.md).

## One ticket, end to end with TDD

Give the lead a ticket with testable acceptance criteria. The lead only
orchestrates: it hands out work, collects results and sends findings back for
fixes. Claude writes; Codex reviews. Nobody reviews their own work.

1. **Plan.** Claude writes the plan; Codex reviews it against the ticket
   (opposite-family review).
2. **Red.** Claude turns each acceptance criterion into tests and runs them
   before implementing. They must fail first.
3. **Green.** Claude implements until those tests pass.
4. **Code review.** Codex checks the diff against the plan and criteria,
   including whether the tests would fail if the code were wrong.
5. **Visual QA.** For a change with a screen, a desktop agent joins the team
   and tests the running app in a real browser using the
   [desktop-visual-qa skill](.claude/skills/desktop-visual-qa/SKILL.md).
   It reads and clicks, then reports findings to the lead; it never edits code.
6. **Pull request.** After fixes and reviews, the developer reads the evidence
   and can run the result. The lead opens the PR; a person decides to merge.

Follow the agents in [Herdr on Linux, Windows Terminal on Windows, or terminal
tabs on macOS](docs/terminal-modes.md), and in the
[ATF web console](docs/web-console.md). Keep the plan, test results and reviews
alongside the ticket so every acceptance criterion can be traced to the PR.

### Video: one ticket, end to end (4:32)


https://github.com/user-attachments/assets/f6d3ff0b-b2ca-43ad-a7ee-ab781a966ac4



## How it works

- Your lead talks to `atf` through MCP; one daemon per user runs all jobs.
- Every job is saved to a local SQLite database before it starts, so a crashed
  lead or bridge never loses it.
- Agents run as real CLI sessions: interactive in Herdr or terminal tabs, or
  headless in the background — your choice at setup, never switched silently.
- When a job finishes, the result is stored first, then the lead gets a short
  wake-up notice through its own session.
- Follow-ups continue the same agent conversation; you can interrupt or stop
  any job.
- Everything runs locally; there is no ATF cloud service, and any external
  connection is opt-in.

## Features

- Claude Code, Codex and Pi as team members (interactive or headless), plus
  Cursor CLI and Factory Droid (headless), with model and effort choices
- Parallel jobs, optional git worktree per job, timeouts
- Visible, interactive agents you can type into — or headless
- Web console on localhost: live activity, follow-ups, stop, new agents, model tiers
- Claude Desktop or Codex Desktop can join a team with a one-time ticket
- Checksum-verified install, upgrade and uninstall; optional start at login

## Skills

Nine general method skills, for any repository and any language. They work
without AgentTeamForge; with it, the second agent runs for you.

- [`atf-start`](skills/atf-start/SKILL.md): explains the four phases and selects the next skill.
- [`atf-prd`](skills/atf-prd/SKILL.md): turns a rough request into a short spec with testable acceptance criteria.
- [`atf-clarify`](skills/atf-clarify/SKILL.md): asks one round of questions, then applies the answers everywhere.
- [`atf-plan`](skills/atf-plan/SKILL.md): writes an implementation plan and checks each code citation first.
- [`atf-criteria-map`](skills/atf-criteria-map/SKILL.md): divides large work so that each criterion has one owner.
- [`atf-test-plan`](skills/atf-test-plan/SKILL.md): gives each criterion named evidence in three test levels.
- [`atf-plan-review`](skills/atf-plan-review/SKILL.md): a model from another vendor reviews the plan.
- [`atf-code-review`](skills/atf-code-review/SKILL.md): a model from another vendor reviews the change.
- [`atf-visual-qa`](skills/atf-visual-qa/SKILL.md): a browser agent tests the running product.

### Install the skills

In Claude Code:

```text
/plugin marketplace add PRFactory-app/agent-team-forge
/plugin install atf-method@agent-team-forge
/reload-plugins
```

In Codex:

```sh
codex plugin marketplace add PRFactory-app/agent-team-forge
codex plugin add atf-method@agent-team-forge
```

Start a new Codex session after the install.

In Claude Code, start with `/atf-method:atf-start`. See the [skills guide](skills/README.md)
for the order of the skills and for how to copy one skill.

## Platform status

- **Linux x64:** tested end to end with real agents.
- **macOS Intel x64:** `osx-x64` release bundle tested on real Intel hardware as of v0.1.7 (tester confirmed v0.1.7-rc2).
- **Windows x64:** supported as of v0.1.0; v0.1.7 live smoke passed on Windows 11 with real Claude Code and Codex agents in Windows Terminal tabs (Pi on Windows not yet tested).
- **macOS arm64:** tested on macOS 26 with real Claude Code, Codex and Pi agents, headless and in kitty, Terminal.app and Herdr; native wake untested.

## PRFactory: tickets, workflows and teamwork

AgentTeamForge is free forever and works fully on its own.
[PRFactory](https://prfactory.dev) is the optional companion for teams. Try it
free with 5 tickets a month; a paid plan covers real projects. It adds:

- **Ticket management:** tickets your agent team picks up, with results posted
  back to the ticket.
- **Prompt templates** for workflows.
- **Portable agents:** move your agent team and its work between computers.
- **Collaboration** with other team members on projects.

The connector is opt-in and off until you run `atf prfactory connect`.

## Licence

AgentTeamForge and its skills are source-available under
[FSL-1.1-MIT](LICENSE), the Functional Source License with MIT as the future
licence. It is not an OSI open source licence.

- **What you may do:** use, copy, modify and redistribute the software for any
  "Permitted Purpose". This includes internal use, non-commercial education and
  non-commercial research.
- **The one limit on purpose:** a "Competing Use" is not permitted. The licence says:

  > A Competing Use means making the Software available to others in a commercial
  > product or service that:
  >
  > 1. substitutes for the Software;
  > 2. substitutes for any other product or service we offer using the Software
  >    that exists as of the date we make the Software available; or
  > 3. offers the same or substantially similar functionality as the Software.

- **Later:** each version is also available under the MIT license from the second
  anniversary of the date on which we make that version available.

This is a summary. The [LICENSE](LICENSE) file has the full terms.

The licences of redistributed third-party components are in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Learn more

- [Usage guide](docs/usage.md) and [install, upgrade, uninstall](docs/install.md)
- [Run ATF on a cloud machine](docs/cloud-machines.md)
- [Launch modes](docs/terminal-modes.md), [web console and model tiers](docs/web-console.md)
- [Architecture](docs/architecture.md) and [platform status](docs/platform-status.md)
- [Contributing](CONTRIBUTING.md) — building from source, tests and how changes are made
