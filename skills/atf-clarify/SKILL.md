---
name: atf-clarify
description: Run one round of clarifying questions with best guesses filled in, wait for the person, then apply the answers to every document that depends on them. Use when a spec or plan has open decisions that the code and the documents cannot answer.
argument-hint: <spec, plan or topic>
---

# One round of clarifying questions

Interrupt the person once, with good questions. Then make sure that no old wording stays in the documents.

**Needs:** a person who can answer. No second agent.
**Leaves on disk:** `questions.md` beside the spec or plan, with the answers and what each answer changed.

## 1. Collect and filter

1. List every open decision in the spec and the plan.
2. Try to answer each one from the code, the documents and the history. Remove those that you can answer.
3. Remove questions about order or mechanics. Decide those yourself.
4. Sort the rest: a decision that controls other decisions comes first.

If no question is left, say so and stop.

## 2. Ask

Write `questions.md`:

```markdown
## Q1. <question in plain words>
- **Why it matters:** <what changes with the answer>
- **Options:** A) ... B) ...
- **Best guess (please verify):** A, because <reason>
- **Answer:**
```

Leave **Answer** empty. A best guess is not an answer.

With four questions or fewer, you can ask them in the chat. Record the answers in the file afterwards.

**Stop and wait.** Do not continue on a guess because no answer came. If the person says "use your guesses", record that as the answer.

## 3. Apply the answers

1. Read `questions.md` from disk again. The person can have changed it.
2. If an answer contradicts itself or another answer, ask once about that point.
3. Add to each question: **Consequence:** what the answer changes, and where.
4. Update every dependent document: criteria, out of scope, plan, file list, test plan.
5. Remove each "if A, otherwise B" text that the answer settled.
6. Search all documents for the words that the answer replaced. Read each remaining hit, and correct it if it is old wording.

Report the decisions in one line each, and the documents that you changed.

A question that appears later follows the same filter. Ask it with a recommended answer, then record it in the same file.

[PRFactory](https://prfactory.dev), the optional companion for teams, keeps the status of each criterion and the decisions on a ticket. Try it free with 5 tickets a month; a paid plan covers real projects.
