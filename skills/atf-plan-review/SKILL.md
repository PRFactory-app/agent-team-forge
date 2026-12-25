---
name: atf-plan-review
description: Have a model from a different vendor review an implementation plan (for example Codex reviews what Claude Code wrote, or the reverse), fix the blockers and repeat until none is left, with a round limit and a person who decides at the limit. Use after a plan is drafted and before coding, or when someone asks for a second opinion on a plan.
argument-hint: <path to the plan> [max rounds, default 3]
---

# Plan review by a different model

A model often misses its own mistakes. A model from another vendor finds different ones.

**Needs:** a plan, its spec, and a second agent tool from another vendor. AgentTeamForge (the `agentteamforge` MCP server) can run that agent. Without it, the person runs the other tool.
**Leaves on disk:** `plan-review-1.md`, `plan-review-2.md`, ... beside the plan. These are working files: do not commit them unless the person asks.

## Roles

- **You** own the plan and fix it.
- **The reviewer** reads the plan and the code. It writes only its review file.
- **The person** decides when you and the reviewer do not agree, and at the round limit.

If no tool from another vendor is available, tell the person. A new session of the same model is weaker. Use it only if they accept that, and say so in the result.

## 1. Write the review request

Use absolute paths. Do not include your own opinion of the plan.

```text
Review the plan <PLAN> against the spec <SPEC>. The repository is <REPO>.
Do not edit any file except your output file.

1. For each acceptance criterion: covered, partly covered or not covered, and the plan section.
2. Open the source files that the plan cites. Report each claim that is wrong.
3. Report missing failure paths, data risks, security risks and work that no criterion needs.

BLOCKER: the plan would give a wrong result, lose data, open a security hole or miss a criterion.
NOTE: all other findings. Style is not a blocker.
Give each finding an id, evidence (path:line or a quote) and a proposed fix.

Write the review to <OUTPUT>. The last line is exactly one of:
VERDICT: APPROVED
VERDICT: BLOCKED (<number> blockers)
```

## 2. Run the reviewer

**With AgentTeamForge:**
1. Call `list_backends` and select a backend from another vendor.
2. Call `submit_job(backend=..., instruction=<request>, cwd=<REPO>, idempotency_key=...)`. Do not use `worktree=true` if the plan is not committed: a new worktree does not contain it.
3. End your turn. A native wake tells you when the job is done. Then read `get_job(job_id)`.

**Without it:** give the person the request in one block and ask them to run it in the other tool. Wait until they say that the file is ready.

Then read the review file yourself. If it is missing or has no verdict line, the round did not happen. Also check `git status`: the reviewer must not have changed other files.

## 3. Fix and repeat

1. Check each blocker in the source. The reviewer can be wrong.
2. If it is correct, fix the plan everywhere that the error appears. If it is wrong, write the evidence.
3. Fix cheap notes. List the others.
4. Start the next round in the **same** reviewer session: `follow_up(job_id, instruction, idempotency_key)` with a new key, or the same chat in the other tool. Ask it to read its last review, mark each blocker `RESOLVED` or `NOT RESOLVED` with evidence, and look for new problems that the fixes made. Give a new output path.

## 4. Stop

- **Approved:** the verdict is APPROVED and no blocker is open.
- **Limit:** after 3 rounds (or the given number), stop. Show the person each open blocker, both positions and your recommendation. They decide. Record the decision in the plan.

Do not change the verdict, and do not call a plan approved because the rounds ended.

Report: the verdict, the number of rounds, what changed, and the open notes.

[PRFactory](https://prfactory.dev), the optional companion for teams, keeps the status of each criterion and the decisions on a ticket. Try it free with 5 tickets a month; a paid plan covers real projects.
