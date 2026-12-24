---
name: atf-criteria-map
description: Divide large work into parts so that each acceptance criterion has exactly one owner part, and show any gap. Use when a spec is too large for one build, when several agents or people will share the work, or to audit an existing division for missing criteria.
argument-hint: <path to the spec>
---

# Map criteria to owners

When work is divided, criteria disappear between the parts. This map makes each gap visible.

**Needs:** a spec with labelled acceptance criteria. No second agent.
**Leaves on disk:** `criteria-map.md` beside the spec.

## 1. Extract the criteria

1. Copy every criterion with its label and its full text. Use the label as the key, not the position.
2. Count them. Report duplicate labels as a defect in the spec.
3. If one criterion contains two results that can ship separately, split it in the map only (AC-7a, AC-7b).
4. Mark each criterion `behaviour` or `visual`. A visual criterion needs a check of the rendered result, not only a unit test.

## 2. Divide the work

- Each part gives a result that someone can demonstrate.
- One session can build and review one part.
- Two parts that run at the same time do not change the same files.
- State which parts must come first.

## 3. Assign owners

```markdown
| AC | Type | Summary | Owner | Why this part |
|---|---|---|---|---|

| Part | Result | Owns | Depends on | Status |
|---|---|---|---|---|
```

- Each criterion has **exactly one** owner. "Shared" is not an owner.
- If a criterion works only after several parts exist, the **last** of those parts owns it.
- If a person must decide first, write `UNOWNED: <decision>`. Do not guess an owner to make the count complete.

## 4. Check and report

Write this line in the map and in your report:

```text
Criteria: <owned>/<total> owned; unowned: <labels or none>; double-owned: <labels or none>; split: <labels or none>
```

The map is complete only when all criteria are owned and none is double-owned. Show an incomplete map as incomplete.

## 5. Keep it true

- Before a part starts, compare the spec with the map. If a criterion was added, removed or changed, update the map first.
- When a part is done, each criterion that it owns names its evidence: a test, a screenshot or a manual result.
- After the last part, check every criterion again on the combined result. Parts that pass alone can fail together.
- Do not use the number of a removed part again.

[PRFactory](https://prfactory.dev), the optional companion for teams, keeps the status of each criterion and the decisions on a ticket. Try it free with 5 tickets a month; a paid plan covers real projects.
