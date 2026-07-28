# netbot Documentation Maintenance Map

Last Updated: 2026-03-16

## Goal

Keep the canonical operator and architecture docs current without deleting important historical context.

This file defines which documents should be treated as active product documentation, which should be treated as historical design context, and which directories should never be edited as source documentation.

## Canonical Documents

These should stay aligned with the current product behavior and code paths.

- `README.md`
  - Primary product overview and operator entry point.
- `docs/local-development.md`
  - Local run, debug, and operator lifecycle guidance.
- `docs/functional-tests.md`
  - Functional validation workflows and live test guidance.
- `docs/control-plane-architecture.md`
  - Current control-plane shape and security model.
- `docs/claude-runtime-integration-plan.md`
  - Claude runtime implementation plan, including per-agent engine selection and bridge design direction.
- `docs/zero-trust-product-architecture.md`
  - Future zero-trust product direction for remote agents, delegated actions, and credential brokering.
- `docs/threat-model.md`
  - Security boundary and mitigation guidance.
- `docs/release-checklist.md`
  - Current release runbook.
- `docs/coding-standards.md`
  - Current architecture guardrails and implementation constraints.

## Historical Or Tactical Documents

These contain important context and should usually be retained, but they are not the primary source of truth for current behavior.

- `CHECKLIST.md`
- `NETBOT_PORT_PLAN.md`
- `DEPLOY_PLAN.md`
- `OPENCLAW_PARITY_GAPS.md`
- `COPILOT_SDK_BRIDGE_DESIGN.md`
- `COPILOT_SDK_RUNTIME_MIGRATION_PLAN.md`
- `docs/agentic-engine-reference-architecture.md`

Rules:

- Retain implementation history that explains why the system looks the way it does.
- Do not silently delete historical design intent unless it is clearly superseded and preserved elsewhere.
- Add a short note when a historical doc is no longer the active source of truth.

## Generated Or Runtime Material

These are not canonical documentation sources and should not be manually maintained as product docs.

- `build/**`
- `data/**`
- `store/**`
- runtime-generated `groups/*/status.json`
- runtime session-state files under `data/sessions/**`

Generated summaries or artifacts may be useful as evidence, but they should not replace canonical docs.
If generated runtime files are accidentally tracked, remove them from the git index and rely on `.gitignore` to keep future runs quiet.

## Review Workflow

When reviewing docs:

1. Update the canonical docs first.
2. Preserve historical docs unless the content is duplicated and safely summarized elsewhere.
3. Prefer adding “current status” or “historical note” language over deleting implementation history.
4. Cross-check operator commands, environment variables, and file paths against current code.
5. Record meaningful architecture or workflow changes in the relevant canonical doc on the same change.

## Current Review Focus

The current high-priority drift checks are:

- runtime wording and credentials in `README.md`
- local operator prerequisites and lifecycle guidance in `docs/local-development.md`
- architecture guardrails in `docs/coding-standards.md`
- security and IPC hardening guidance in `docs/threat-model.md`
- control-plane and task-management behavior in `docs/control-plane-architecture.md`
- Claude runtime bridge and per-agent engine selection in `docs/claude-runtime-integration-plan.md`
- zero-trust product direction in `docs/zero-trust-product-architecture.md`
- channel setup guides that describe runtime credentials or local test harnesses