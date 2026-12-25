---
name: atf-plan
description: Write an implementation plan in which every cited file, symbol and behaviour was checked in the source first, and every acceptance criterion has a step and a test. Use when a spec or ticket is approved and the work needs a plan before coding.
argument-hint: <path to the spec>
---

# Write an implementation plan

Most bad plans fail because they cite code from memory. Open the source before you cite it.

**Needs:** an approved spec with acceptance criteria, and read access to the code. No second agent.
**Leaves on disk:** `plan.md` beside the spec. It does not change code.

If there are no acceptance criteria, stop. Write them with the person first.

## 1. Map the current state

Find the entry points, the data and the tests that the change touches. Read the important files yourself. A search summary is not enough.

## 2. Verify before you cite

Do both checks for each claim that the plan depends on.

- **It exists.** Open the file and confirm the path, the line and the exact name or signature. Include routes, configuration keys, enum values and test helpers.
- **It behaves as you say.** Read the control flow. Does it throw, or does it hide the error? What does it return when nothing changed? Which check runs first? For an external format or API, read the official documentation.

If you cannot verify a claim, mark it `UNVERIFIED` and say how to check it. Do not write it as a fact.

## 3. Write the plan

```markdown
# Plan: <title>
Based on commit <short sha>, spec <path>

## 1. Current state
<verified pointers: path:line and what the code does there>

## 2. Design
<one selected solution, and why. Data and contract changes, exact names>
<existing data: a migration, compatible reads, or "none exists", with the evidence>

## 3. Steps
<ordered steps. Each one is small, testable and names its criteria>

## 4. Files
<New / Edit / Delete, one line each>

## 5. Criteria
| AC | Step | Reached from (entry point) | Test |
|---|---|---|---|

## 6. Risks
<what can go wrong, how we see it, how we go back>
```

Rules:
- Select one option. If only a person can decide, ask. Do not leave "A or B" in the plan.
- "Reached from" is the real caller: an endpoint, a command, a UI event, a schedule. A test is not a caller. If no caller exists, add a step that makes one.
- Use the patterns, libraries and test framework that the repository already has.
- For access rules or tenant separation, list every read and write path that needs the check.
- Do not add work that no criterion needs.

## 4. Check before you hand it over

1. Each criterion has a step, an entry point and a test.
2. Each cited path and name resolves now. Search for them again.
3. No text contradicts the spec or an answered question.

Show the path, a short summary, the risks and any `UNVERIFIED` claim. Wait for approval before the implementation starts.

If the code changed after the commit in the header, repeat step 2 before you build.

[PRFactory](https://prfactory.dev), the optional companion for teams, keeps the status of each criterion and the decisions on a ticket. Try it free with 5 tickets a month; a paid plan covers real projects.
