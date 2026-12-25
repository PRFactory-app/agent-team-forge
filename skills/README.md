# Method skills

Nine general skills for work with coding agents. They work in any repository
and any language. Each one stands alone, so you can install all of them or copy one.

The method has one idea: write testable acceptance criteria first, then make
every later step point back to them.

## Install

In Claude Code:

```text
/plugin marketplace add PRFactory-app/agent-team-forge
/plugin install atf-method@agent-team-forge
/reload-plugins
```

Then start with `/atf-method:atf-start`, or describe your task. Claude Code
selects a skill from its description.

In Codex:

```sh
codex plugin marketplace add PRFactory-app/agent-team-forge
codex plugin add atf-method@agent-team-forge
```

Start a new Codex session after the install.

To use one skill without the plugin, copy its folder:

- Claude Code: to `.claude/skills/` in your repository or to `~/.claude/skills/`. The command is then `/atf-prd`.
- Codex: to `.agents/skills/` in your repository or to `~/.agents/skills/`.

If you add a skill to this folder, also add it to `skills` in
[`.claude-plugin/plugin.json`](.claude-plugin/plugin.json).

## The four phases

| Phase | Order | Skill | Result |
|---|---|---|---|
| 1. Requirements | 1 | [`atf-prd`](atf-prd/SKILL.md) | `spec.md` with criteria AC-1, AC-2, ... |
| | when a decision is open | [`atf-clarify`](atf-clarify/SKILL.md) | `questions.md` with answers |
| 2. Plan | for large work | [`atf-criteria-map`](atf-criteria-map/SKILL.md) | `criteria-map.md` |
| | 2 | [`atf-plan`](atf-plan/SKILL.md) | `plan.md` |
| | 3 | [`atf-test-plan`](atf-test-plan/SKILL.md) | `test-plan.md` with an AC matrix |
| | 4 | [`atf-plan-review`](atf-plan-review/SKILL.md) | `plan-review-N.md` with a verdict |
| 3. Implementation | 5 | No skill: failing tests first, then code | Code and tests |
| | 6 | [`atf-code-review`](atf-code-review/SKILL.md) | `code-review-N.md` with a verdict |
| 4. Verification | 7, for a change with a screen | [`atf-visual-qa`](atf-visual-qa/SKILL.md) | Findings, screenshots and a verdict |

[`atf-start`](atf-start/SKILL.md) explains the phases and selects the next
skill. Small work does not need every step.

## What the skills need

- `atf-plan-review` and `atf-code-review` need a second agent tool from another vendor.
- `atf-visual-qa` needs an agent that can control a browser.
- The other skills need one agent and a person.

[AgentTeamForge](../README.md) runs the second agent for you. If you do not have
it, the skill gives you a prompt to paste in the other tool.

The [`desktop-visual-qa`](../.claude/skills/desktop-visual-qa/SKILL.md) skill in
this repository is a longer version of visual QA for AgentTeamForge leads.

## Licence

The skills use the licence of the repository, FSL-1.1-MIT. It is a
source-available licence. See the
[licence text](https://github.com/PRFactory-app/agent-team-forge/blob/main/LICENSE).

## PRFactory

[PRFactory](https://prfactory.dev) is the optional companion for teams: tickets,
shared workflows and status for each acceptance criterion. Try it free with 5
tickets a month; a paid plan covers real projects.
