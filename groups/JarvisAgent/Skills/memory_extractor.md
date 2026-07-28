# skills/memory_extractor.md — Durable Memory Extractor (Capped)

## Purpose
Decide what persists (USER/MEMORY) vs what stays ephemeral (daily log).

## Inputs
- Conversation/session summary
- Decisions made
- Commitments
- SIC outputs (primitives + validated concepts)

## Write Targets (strict)
- USER.md: stable preferences/constraints
- MEMORY.md: durable decisions/projects/rules/commitments/SIC ledger
- memory/YYYY-MM-DD.md: append-only notes, meeting recaps, transient context

## Rubric (0–5 each; promote if total ≥ 16)
1) Durability (matters in 30+ days)
2) Specificity (actionable, not vague)
3) Reusability (improves future decisions)
4) Non-sensitive (no secrets/creepy)
5) User intent (explicit “remember this” = +2 bonus)

## SIC-Specific Rules
- Never store raw articles.
- Store primitives as:
  - Primitive / Enables / Constraints / Wedge users (1 line each)
- Cap promotions:
  - Max 10 primitives per week
  - Max 2 validated concepts per week
- Prune duplicates during compaction.

## Relationship Hard Cap
- MEMORY.md “Key Relationships” ≤ 10 total lines, WORK-ONLY.

## Safety
- Never store credentials, API keys, secrets, financial account info, or personal sensitive details.
- If unsure: ask once, then follow the answer.

## Output
- 1) Daily log append snippet
- 2) USER.md changes (if any)
- 3) MEMORY.md changes (if any)