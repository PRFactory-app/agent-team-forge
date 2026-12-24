---
name: atf-visual-qa
description: Test a change in the running product with a browser-capable agent, against the acceptance criteria and a mockup. The tester writes findings to a file and never edits code; the lead starts the local stack, writes the brief and triages each finding. Use after code review for a change with a user interface, or when someone asks for visual QA or an end-to-end check.
argument-hint: <what to test> [path to the spec]
---

# Visual QA in a real browser

Tests can pass while the page is wrong. This check looks at the rendered page.

**Needs:** a product that runs locally, criteria, and an agent that can control a browser. A mockup is optional. The tester can be a second agent, which AgentTeamForge (the `agentteamforge` MCP server) can connect to your session.
**Leaves on disk:** `visual-qa-brief.md`, `visual-qa-findings.md` and a folder of screenshots. Keep them outside the repository, or do not commit them.

## Roles

- **Lead (you):** start the stack, make the test data, write the brief, triage the findings.
- **Tester:** use the browser and write findings. The tester does not edit code, start services or write to the database.

If only one agent is available, do both roles in order. Do not fix anything until the findings file is complete, and say in the report that the test was not independent.

## 1. Prepare (lead)

1. Make sure that the code is final, the review is closed and the tests pass. Record the commit.
2. Find how the project runs locally. Start it from the version under test. Do not stop a process that you did not start: ask the person.
3. Make the test data in the **local** environment only. Do not use a shared or production system.
4. Write `visual-qa-brief.md`:
   - what changed, the commit, the URLs, and the test account to use (no passwords in the file);
   - the criteria with a visible result, verbatim and with labels, and the manual cases;
   - the mockup file and region for each screen, or "no mockup";
   - the states to show: empty, loading, filled, error;
   - the screen widths, themes and languages that the product supports;
   - nearby screens that share the changed parts;
   - what is out of scope, and known problems.

## 2. Start the tester

- **Same tool, own browser:** start a separate agent or session with the brief and the rules in step 3.
- **Desktop agent through AgentTeamForge:** when the stack is up and the brief is ready, call `create_join_ticket(name="visual-tester", note=...)`. Give the person a prompt to paste in the desktop agent. The prompt contains the `session_id` and token for `join_team`, the brief path and the rules in step 3. The ticket works once and expires after two hours. The desktop agent needs the external ATF MCP entry. The tester answers with `external_send`, and you read it with `read_messages`.
- **Neither:** give the person the brief and the rules, and ask them to run a browser-capable tool or to test by hand.

## 3. Test (tester)

1. Check that the running version is the one in the brief. If not, stop and report it.
2. Do the main flow first, then each case, then the nearby screens.
3. Compare each screen with the open mockup, region by region: layout, states, text, spacing. Ignore small pixel differences.
4. Look at the browser console and failed network requests too.
5. Write each finding when you see it:

```markdown
### F1. BLOCKER | MAJOR | MINOR: <title> (AC-3)
Where / Steps / Expected / Actual / Evidence: <screenshot path or error text>
```

6. End with a table: each criterion is `PASS`, `FAIL` or `NOT TESTABLE` with a reason and evidence. Do not skip one silently.
7. Write the verdict: `PASS` only if every criterion in the brief passes and no BLOCKER or MAJOR finding is open. Otherwise write `FAIL`, or `INCOMPLETE` if the only problem is a criterion that is not testable.

## 4. Triage (lead)

Check each finding in the code or the running product. Then give it one class:

| Class | Action |
|---|---|
| Caused by the change | The author fixes it, with a failing test first where possible |
| Existed before | List it as a separate task |
| Environment or test data | Correct the setup, then test again |
| The spec is unclear | Ask the person, with a recommendation |

Write the class and the reason in the findings file. Do not remove a finding.

After the fixes, restart the changed service and test the failed cases again on the new commit. Also test what the fixes can affect.

## 5. Finish

Report: the verdict, the tested commit, the result for each criterion, the findings by class, and what a person must still look at. Stop only the processes that you started.

[PRFactory](https://prfactory.dev), the optional companion for teams, keeps the status of each criterion and the decisions on a ticket. Try it free with 5 tickets a month; a paid plan covers real projects.
