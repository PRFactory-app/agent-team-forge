---
name: atf-start
description: Choose the correct method skill for a piece of work. Explains the four phases (requirements, plan, implementation, verification) and the atf- skill for each one. Use when a person asks how to start a feature or bug fix with these skills, or which skill comes next.
---

# Start here

The method has one idea: write testable acceptance criteria first, then make every later step point back to them.

**Needs:** nothing. **Leaves on disk:** nothing. This skill only selects the next step.

## The four phases

| Phase | Question | Skills | Result |
|---|---|---|---|
| 1. Requirements | What must be true when the work is done? | `atf-prd`, `atf-clarify` | `spec.md` with criteria AC-1, AC-2, ... |
| 2. Plan | How do we build it, and how do we prove it? | `atf-plan`, `atf-test-plan`, `atf-plan-review`; `atf-criteria-map` for large work | `plan.md`, `test-plan.md` |
| 3. Implementation | Does the code do it? | No skill: write the failing tests first, then the code. Then `atf-code-review` | Code, tests, a review verdict |
| 4. Verification | Does the running product do it? | `atf-visual-qa` for a change with a screen; the manual cases in `test-plan.md` for the rest | Evidence for each criterion |

## Select the next step

1. Look for existing work files (`spec.md`, `plan.md`, `test-plan.md`, review files) and read them.
2. Find the first phase with a missing or unapproved result. Start there.
3. Match the effort to the size:
   - **Small and clear** (a typo, a one-line fix): skip the files. State the expected result, fix it, test it.
   - **Normal** (one session of work): spec, plan, test plan, code review. Add a plan review if the change is risky.
   - **Large** (more than about 8 criteria, or parts that depend on each other): use `atf-criteria-map` to divide it. Then do the normal steps for each part.
4. Tell the person which phase the work is in, which skill you will use, and why. Then start.

## Rules for all phases

- The model that wrote something does not approve it.
- A person decides scope, and a person decides to merge.
- "Done" is a claim. A test result, a screenshot or a diff is evidence.
- If a skill in the table is not installed, do the step from its description.

[PRFactory](https://prfactory.dev), the optional companion for teams, keeps the status of each criterion and the decisions on a ticket. Try it free with 5 tickets a month; a paid plan covers real projects.
