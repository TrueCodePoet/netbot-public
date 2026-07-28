# netbot Coding Standards and Architecture Guardrails

Last Updated: 2026-02-17

## Goals

- Keep behavior deterministic and observable.
- Prefer Linux-first operational compatibility.
- Enforce security boundaries around mounts, IPC, and session isolation.

## Coding Standards

- Target framework: `.NET 10`.
- Nullable reference types: enabled for all projects.
- Public contracts belong in `netbot.Core`; environment-specific behavior belongs in `netbot.Infrastructure`.
- Avoid simulation shims for runtime/container/channel paths in production code.
- Prefer small, composable records and interfaces for boundaries (`Core/*`).
- Use explicit argument validation on externally-triggered flows (CLI, IPC, channel ingress).

## Architecture Guardrails

- Agent execution path uses `IAgentRuntime` with the bot-container bridge as the active runtime backend.
- Container execution path uses Linux container CLIs (`docker`/`podman`) through `ILinuxContainerRunner`.
- Host mounts must pass allowlist + blocked-pattern checks.
- Non-main groups are limited to group namespace mount paths and read-only defaults.
- Secrets are passed via environment values (`SecretEnvironment`), not via file mounts.
- Group sessions are isolated by group folder key.
- Bot-authored messages are filtered from reprocessing paths.

## Testing Guardrails

- Every security-sensitive behavior change must include a test:
  - mount allowlist rejection,
  - namespace boundary enforcement,
  - non-main read-only default,
  - secret-file mount rejection,
  - session isolation across groups.
- CI baseline runs restore/build/test on Linux and Windows.
