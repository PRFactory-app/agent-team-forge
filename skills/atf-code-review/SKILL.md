---
name: atf-code-review
description: Have a model from a different vendor than the author review a code change against its acceptance criteria, send the blockers back to the author and repeat until none is left, with a round limit and a person who decides at the limit. Use when an implementation is reported done and before it is merged, or when someone asks for an independent review of a diff.
argument-hint: <branch, commit range or "uncommitted"> [max rounds, default 3]
---

# Code review by a different model

The tool that wrote the code does not approve it.

**Needs:** a change in git, its criteria if they exist, and a second agent tool from another vendor. AgentTeamForge (the `agentteamforge` MCP server) can run that agent. Without it, the person runs the other tool.
**Leaves on disk:** `code-review-1.md`, `code-review-2.md`, ... beside the spec, or outside the repository if there is no spec. These are working files: do not commit them unless the person asks.

## 1. Check the claim first

Do this before you use a reviewer:
1. Read `git status` and the diff. Confirm that the change is there, not only that files changed.
2. Run the build and the related tests, or read the output of a run on this exact version.
3. Check that each test in the test plan exists.
4. Send missing work back to the author now. Do not spend a review round on it.

## 2. Write the review request

Use absolute paths. Name the exact version. Do not include your own opinion.

```text
Review the change <RANGE> in <REPO>. Criteria: <SPEC>. Plan: <PLAN or none>.
Do not edit any file except your output file.

1. For each acceptance criterion: pass, partly or fail, with path:line.
2. Look for real bugs: wrong logic, unhandled failures, data loss, races, missing access checks, broken callers.
3. For each new function, endpoint or event, find a real caller. A test is not a caller. Report code that nothing reaches.
4. For each test: would it fail if the code were wrong? Report tests that prove nothing.
5. Report changes outside the scope.

BLOCKER: a bug, a failed criterion, a security hole, or a criterion with no real test.
NOTE: all other findings. Style is not a blocker.
Give each finding an id, path:line, a concrete failure example and a proposed fix.

Write the review to <OUTPUT>. The last line is exactly one of:
VERDICT: APPROVED
VERDICT: BLOCKED (<number> blockers)
```

## 3. Run the reviewer

**With AgentTeamForge:**
1. Call `list_backends` and select a backend from another vendor than the author.
2. Call `submit_job(backend=..., instruction=<request>, cwd=<checkout with the change>, idempotency_key=...)`. Do not use `worktree=true` for an uncommitted change: a new worktree does not contain it.
3. End your turn. A native wake tells you when the job is done. Then read `get_job(job_id)`.

**Without it:** give the person the request in one block and ask them to run it in the other tool. Wait until they say that the file is ready.

Read the review file yourself. If it is missing or has no verdict line, the round did not happen. Check `git status` for changes that the reviewer must not make.

## 4. Fix and repeat

1. Check each blocker in the code. If it is wrong, write the evidence for the next round.
2. The **author** fixes the correct ones, with a failing test first where possible. The reviewer does not fix code: if it does, it is no longer independent.
3. Run the tests again.
4. Start the next round in the **same** reviewer session: `follow_up(job_id, instruction, idempotency_key)` with a new key, or the same chat in the other tool. Name the new version. Ask for `RESOLVED` or `NOT RESOLVED` for each blocker, and for new problems that the fixes made. Give a new output path.

## 5. Stop

- **Approved:** the verdict is APPROVED, no blocker is open, and the tests pass on the reviewed version. A later code change needs a new check.
- **Limit:** after 3 rounds (or the given number), stop. Show the person each open blocker, both positions and your recommendation. They decide.

Report: the verdict, the reviewed version, the number of rounds, the test result, and the open notes. A person decides to merge.

[PRFactory](https://prfactory.dev), the optional companion for teams, keeps the status of each criterion and the decisions on a ticket. Try it free with 5 tickets a month; a paid plan covers real projects.
