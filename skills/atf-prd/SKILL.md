---
name: atf-prd
description: Turn a rough request into a short product spec with testable acceptance criteria. Scans the code first, asks the person only what cannot be derived, checks the blast radius and the size. Use when someone describes a feature, improvement or bug that needs a spec, PRD or ticket text before planning or coding.
argument-hint: <rough request>
---

# Write a short spec

Describe WHAT must be true and WHY. Do not describe HOW to build it.

**Needs:** read access to the code, and a person who can approve. No second agent.
**Leaves on disk:** `spec.md` in the work folder. Use the folder that the repository already has for specs. If it has none, use `specs/<slug>/`. Do not commit it unless the person asks.

If the person only asks how something works, answer the question. Do not write a spec.

## 1. Scan first

1. Read the project instructions and the documents for the affected area.
2. Find the code that the request touches. Limit this to a few minutes: you define scope, you do not plan.
3. List the **blast radius**: the flows that read or depend on what changes, other routes into the same code, and where a user sees a failure.
4. Note each architecture or security rule that the request can break.

## 2. Ask only what you cannot derive

If the code or the documents answer a question, do not ask it. Ask about intent, scope and priority.
Put all questions in one round. Give your best guess for each one, then wait. If nothing is unclear, say so and continue.

## 3. Write the spec

```markdown
# <Title>
**Status:** Draft

## Original request
> <the person's words, verbatim>

## Background and goal
<why this is important, and the result we want>

## Behaviour
<what the user sees: the normal flow and the important edge cases>

## Out of scope
- <item, with the reason>

## Acceptance criteria
- [ ] AC-1: Given <situation>, when <action>, then <the main result, where the user sees it>.
- [ ] AC-2: Given <failure>, when <action>, then <what the user sees>.

## Blast radius
| Flow | Effect | Covered by |
|---|---|---|
| <flow> | <effect> | AC-2, or "Out of scope: <reason>" |
```

For a bug, replace "Background and goal" and "Behaviour" with: steps to reproduce, expected result, actual result (exact error text), severity.

Rules for criteria:
- One criterion is one testable statement. A different person can decide pass or fail without a question to you.
- Use exact values. Do not write "fast", "correct" or "user-friendly".
- Write at least one criterion for the purpose of the change.
- Write one criterion for each new failure path. A failure that only a log shows is a defect.
- Keep the labels stable. Do not renumber them after approval.
- Do not write file paths or class names in the spec. They belong in the plan.

## 4. Check before you show it

- **Blast radius:** each row has a criterion or an out-of-scope reason. A row with neither blocks the draft.
- **Size:** the work is too large for one build if it has more than about 8 criteria, crosses several layers, or has parts that must come in order. If so, recommend a division into parts and give the reason.

Show the path and a short summary. Change the draft until the person approves it. Then set the status to Approved.

The next step is a plan (`atf-plan`), or a division into parts (`atf-criteria-map`) for large work.

[PRFactory](https://prfactory.dev), the optional companion for teams, keeps the status of each criterion and the decisions on a ticket. Try it free with 5 tickets a month; a paid plan covers real projects.
