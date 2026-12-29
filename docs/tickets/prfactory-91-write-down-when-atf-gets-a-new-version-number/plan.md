# PRFACTORY-91: Implementation plan

## 1. Current state

All references are to commit `89a460f5`, which is also the commit of the tag `v0.2.22`.

- `AGENTS.md` has 98 lines and five `##` sections. The last section is "Repository discipline" (lines 89-98). No section gives a rule for version numbers.
- `CONTRIBUTING.md` has the section "Releases" (`### Releases`, line 71). Lines 73-74 say that a `vX.Y.Z` tag runs `.github/workflows/release.yml`, and that the version comes from the tag. They do not say which number to use.
- `.github/workflows/release.yml` starts on `v*` tags (lines 2-4). It removes the `v` from the tag name and gives the result to `scripts/release-build.sh` (line 85). A tag that contains `-` becomes a prerelease. No version number in a file must change for a release.
- The newest release tag is `v0.2.22`. There is no `v0.3*` or `v1*` tag.
- Condition 1 is in 0.2.22. `docs/usage.md` documents `atf drain`, and `src/AgentTeamForge.Host/Program.cs:55` starts it. Commit `89a460f5` is in `v0.2.22` and not in `v0.2.21`.
- Condition 2 is in 0.2.22, from the same commit. `docs/prfactory-connector.md:105-111` says that a changed host name keeps the same machine.
- `docs/cloud-machines.md` does not exist.
- No heading in `AGENTS.md` has the name "Versions", so the anchor `#versions` is free.
- No file in `src`, `tests`, `scripts` or `.github` refers to `AGENTS.md`.

Rules that apply: `AGENTS.md` requires documentation in English and forbids tests that assert on prose or formatting. `docs/architecture.md` has no rule that this change touches.

## 2. Target data model

Not applicable. The change has no types, fields or schema.

### 2.1 Existing data

Ignore. The change does not touch stored data.

Sections 2.2 and 2.3 are not applicable. There is no interface and no scoped data.

## 3. Work breakdown

### Step 1: Add the section to `AGENTS.md`

Add one empty line after line 98, then add this exact text at the end of the file:

```markdown
## Versions

- A release goes out when a change is ready and tested. There is no limit on
  how often.
- The last number goes up for each release, also when it has a new feature.
- The middle number goes up only when the goal of that number is reached. The
  next number is 0.3.0.
- Goal of 0.3.0: ATF runs on a machine with no person at it. The goal is
  reached when all of these conditions are true:
  1. A machine can be stopped without loss of work (`atf drain`, in 0.2.22).
  2. A machine keeps its identity when its host name changes (in 0.2.22).
  3. `docs/cloud-machines.md` is published, and its script ran from the start
     to the end on a new Linux machine.
  4. One command shows with its exit code if the machine is connected to
     PRFactory.
  5. A released version did a real ticket on Linux, on Windows and on a Mac.
- If one or more conditions are not true, the goal is not reached. The release
  stays in 0.2.x.
- When all five conditions are true, the next release is 0.3.0. The same change
  writes the goal of 0.4.0 in this section.
- 1.0.0: the commands, the settings and the upgrade path become a promise to
  users. The product owner decides.
```

The section has 22 lines with the heading and the empty line. The limit is 24.

### Step 2: Add the link to `CONTRIBUTING.md`

Add this exact line directly after line 74, in the first paragraph of "Releases":

```markdown
[Versions](AGENTS.md#versions) in AGENTS.md says which number a release gets.
```

### Requirements for both steps

- Write `docs/cloud-machines.md` as a path in code format. Do not make it a link.
- Do not add a status to a condition. Keep only the two notes "in 0.2.22".
- Do not change other lines in the two files.
- Use a Conventional Commit message in English, for example `docs: say when ATF gets a new version number (PRFACTORY-91)`.

### Cases that the text must answer

| Case | Answer in the section |
|---|---|
| Bug fix, goal of 0.3.0 not reached | The last number goes up. |
| New feature, goal of 0.3.0 not reached | The last number goes up. |
| Four of five conditions are true | The goal is not reached. The release stays in 0.2.x. |
| All five conditions are true | The next release is 0.3.0, and the same change writes the goal of 0.4.0. |
| Someone proposes 1.0.0 | The product owner decides. |
| A second release on the same day | There is no limit on how often. |

## 4. File change list

| File | Change |
|---|---|
| `AGENTS.md` | Modified: new section "Versions" at the end. |
| `CONTRIBUTING.md` | Modified: one new line in "Releases". |
| `docs/tickets/prfactory-91-write-down-when-atf-gets-a-new-version-number/plan.md` | New: this plan. |

Confirmed as unchanged: `.github/workflows/release.yml`, `scripts/release-build.sh`, `docs/usage.md`, `docs/prfactory-connector.md`, and all files in `src` and `tests`. `docs/cloud-machines.md` is not created here.

## 5. Test plan

All checks are manual. `AGENTS.md` and `CONTRIBUTING.md` forbid tests that assert on prose, so this change adds no automated test.

- **AC-1, manual:** Read only the section. Answer each case in the table in section 3. Each case has one answer.
- **AC-2, manual:** Compare the goal and the five conditions with the text of AC-2. All six items are there, and the text says that all conditions must be true.
- **AC-3, manual:** Open `CONTRIBUTING.md` on the pushed branch on GitHub and select the link "Versions". The section in `AGENTS.md` opens.
- **AC-4, manual:** Find the statement about "ready and tested" and "no limit on how often" in the first item.
- **AC-5, manual:** Find the statement that the last number goes up also for a new feature, and that the middle number goes up only for a reached goal.
- **AC-6, manual:** Find the statement that the goal is not reached and that the release stays in 0.2.x.
- **AC-7, manual:** Find the statement that the next release is 0.3.0 and that the same change writes the goal of 0.4.0.
- **AC-8, manual:** Find the three parts of the promise and the statement that the product owner decides.
- **AC-9, manual:** Run `sed -n '/^## Versions$/,$p' AGENTS.md | wc -l`. The result is 22. Read the text against the rules of Simplified Technical English.
- **AC-10, manual:** Run `git diff --name-only main...HEAD` and `git log --format=%s main..HEAD`. The first list has only `.md` files. Each message in the second list is a Conventional Commit in English.

```routing
{ "surface": "Backend", "needsVisualQa": false }
```

## 6. Risks & open questions

- **Evidence for conditions 3, 4 and 5 (open, does not block).** The approved requirement keeps no status in the section, and it names no place for the evidence. The agent must find it in the documentation, the releases and the tickets. If the agent cannot confirm a condition, the safe choice is 0.2.x. The section does not state this rule, because the ticket does not ask for it.
- **Meaning of "the same change" (assumption).** The version comes from the tag, so no commit contains the number. This plan reads "the same change" as the last change that is merged before the `v0.3.0` tag.
- **The text becomes old after 0.3.0.** The change that releases 0.3.0 must replace the goal, the conditions and "0.2.x". The section tells the agent to write the new goal.
- **Conditions 1 and 2.** The check covered the documentation, the start of the `atf drain` command and the content of the tag. It did not run a drain or change a host name.
