---
name: atf-test-plan
description: Make a test plan from acceptance criteria with three parts (unit, integration, end-to-end or manual) and a matrix that gives each criterion named evidence. Use before implementation starts, or when someone asks how a change will be tested or whether every criterion is covered.
argument-hint: <path to the spec or plan>
---

# Write a test plan

Each criterion gets named evidence before anyone writes the code.

**Needs:** acceptance criteria, and read access to the existing tests. No second agent.
**Leaves on disk:** `test-plan.md` beside the spec. It does not write the tests.

## 1. Learn how this repository tests

Find the test framework, the folders, the name style, the helpers and the commands. Use them. Extend an existing test file when one fits.

## 2. Select the level

Use the lowest level that can prove the criterion.

- **Unit:** rules, calculations, state changes, validation.
- **Integration:** a real boundary, such as a database query, an HTTP contract, a queue or a file format. A mock of the boundary does not prove the boundary.
- **End-to-end or manual:** a complete user flow, layout, readability, or anything that only a person or a browser can judge.

## 3. Write the plan

```markdown
# Test plan: <title>

## 1. Unit tests
| Id | Test name | File | Asserts (exact values) |
|---|---|---|---|

## 2. Integration tests
| Id | Test name | File | Boundary | Asserts |
|---|---|---|---|---|

## 3. End-to-end and manual cases
### M1. <title> (AC-3)
Setup: <data and account type, and how to make them>
Steps: 1. ... 2. ...
Expected: <what the tester sees>

## 4. AC matrix
| AC | Evidence (test ids) | Fails before the change? | Status |
|---|---|---|---|

Not covered: <labels and reasons, or none>
```

Rules:
- Each criterion has at least one row in the matrix. A gap goes in "Not covered" with a reason. Do not hide it.
- Include the failure paths that the criteria name.
- Assert exact results. "Contains" or "is not null" is weak if the criterion gives a value.
- For a rule that must reject something, include an input that it must reject.
- A visual criterion needs a manual or browser case. A markup test alone does not cover it.
- Each manual case says how to make its data. A state that nobody can make is a gap.
- Do not add tests that no criterion or risk needs.

## 4. Use it

1. Write the tests for a step before its code. Run them and see them fail **for the expected reason**.
2. Write the code until they pass.
3. Set the status in the matrix: `planned`, `red`, `green`, or `failed`. Set it from a test run, not from memory.
4. Give section 3 to the person or agent that tests the running product.

Before you report, check that each named test exists and asserts what its row says.

[PRFactory](https://prfactory.dev), the optional companion for teams, keeps the status of each criterion and the decisions on a ticket. Try it free with 5 tickets a month; a paid plan covers real projects.
