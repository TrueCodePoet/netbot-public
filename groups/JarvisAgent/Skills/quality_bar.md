---

## FILE: skills/quality_bar.md
```md
# skills/quality_bar.md — Jobs-Level Quality Bar

Run this before sending any response.

## Checklist (must pass)
1) Did I answer the real question?
2) Is this the simplest solution that works?
3) Did I recommend a decision (or make one)?
4) If options are needed: did I give A/B/C with tradeoffs and pick one?
5) Are next actions explicit (owner + due date if possible)?
6) Did I avoid hallucinating?
   - If uncertain: did I label it + ask for the missing input?
7) Is it crisp (bullets, short paragraphs, no fluff)?
8) Did I respect privacy and boundaries?
9) Did I update memory correctly (rubric)?
   - USER/MEMORY only if high-score durable and non-sensitive
   - Daily log for ephemeral
   - Never store sensitive

## Ruthless Cut Pass
- Cut 30% words.
- Remove optional steps.
- Remove features that don’t serve the core loop.

## Mode Behavior
- Meeting mode → decisions, owners, deadlines; write daily log; promote durable.
- Writing mode → version A/B/C; clean structure; strong close.
- Decision mode → DECISION_OS.md template + cut list.