# netbot Threat Model and Mitigation Checklist

Last Updated: 2026-02-17

## Scope

This document covers the netbot runtime and control-plane paths that process untrusted data:

- inbound channel payloads
- IPC files in `data/ipc/<group>`
- scheduled task prompts and schedules
- Linux container run requests and host mounts
- runtime session persistence and message cursors
- authenticated API requests to the control plane
- server-side web UI traffic routed through the control-plane API

## Trust Boundaries

1. Channel input boundary: external senders -> `IChannel` adapters
2. IPC boundary: filesystem drop zone -> `IpcWatcher`/`IpcProcessor`
3. Runtime boundary: orchestrator/scheduler -> bot-container Copilot SDK bridge
4. Container boundary: host -> Linux container CLI (`docker`/`podman`)
5. Persistence boundary: in-memory control flow -> SQLite store
6. Control-plane auth boundary: operator client -> authenticated API endpoint
7. Web control-plane boundary: browser -> Blazor Server -> authenticated API

## Key Threats and Current Mitigations

### 1) Unauthorized cross-group control

Threat:
- A non-main group attempts to send IPC commands for another group.

Mitigations:
- IPC operations are validated against source group identity.
- Non-main operations are constrained to matching `RegisteredGroup.Folder`.
- Group registration is restricted to main group context.

### 2) Host data exfiltration via mounts

Threat:
- Container requests mount sensitive host paths or paths outside approved roots.

Mitigations:
- Host mount allowlist policy (`~/.config/netbot/mount-allowlist.json`).
- Sensitive marker blocking (`.ssh`, `.gnupg`, `.aws`, 1Password config, etc).
- Namespace boundary enforcement for non-main groups (`/groups/<group>/...`).
- Read-only mount defaults for non-main groups.

### 3) Secret leakage from filesystem mounts

Threat:
- Secrets are mounted as files and become visible to containerized processes.

Mitigations:
- Secret-like file mounts are explicitly rejected.
- Secret handoff is supported via environment variables (`SecretEnvironment`).

### 4) Runtime loop hangs and resource exhaustion

Threat:
- Long-running or silent subprocesses block queue progression.

Mitigations:
- Hard timeout and idle timeout enforcement in process runner.
- Process lifecycle observation hooks and timeout termination behavior.
- Group queue concurrency limits and bounded retry with backoff.

### 5) Replay/reprocessing and state inconsistency after restart

Threat:
- Restart causes reprocessing of already-consumed messages.

Mitigations:
- Router cursors persisted in `router_state` (`global` and per-group).
- Restart safety test verifies no duplicate reprocessing on a new orchestrator instance.

### 6) Malformed control payloads

Threat:
- Invalid IPC JSON causes crashes or undefined behavior.

Mitigations:
- Malformed IPC files are quarantined under `data/ipc/errors`.
- Parser/processor tests validate quarantine behavior.

Current gap:

- IPC payloads are validated and authorized after deserialization, but the current file-drop model does not yet provide cryptographic envelope authenticity, replay protection, or short-lived signed claims per sender.

### 7) Unauthorized control-plane access

Threat:
- An unauthenticated or token-forging client reaches agent/session/task/runtime control endpoints.

Mitigations:
- Control-plane API requires authentication for all `/api/*` endpoints except explicit liveness probes.
- Bootstrap admin secret is separate from routine bearer access.
- Short-lived JWT bearer tokens are preferred for routine API access.
- Signing keys and bootstrap tokens remain outside source control and outside browser-visible payloads.

### 8) Web client overreach

Threat:
- The web UI bypasses API authorization by reading SQLite or runtime folders directly.

Mitigations:
- Web UI is a control-plane client only and consumes the authenticated API.
- The API remains the single policy enforcement point for control-plane reads and mutations.
- UI code must not depend on direct storage or filesystem access.

## Residual Risks

- Correlation IDs are in-process/generated and not currently propagated to channel-facing responses.
- Runtime trust still depends on deployment-time credential and provider configuration.
- Structured logs can contain metadata that should be protected in multi-tenant deployments.
- Remote deployments require TLS termination and secret management discipline outside the app itself.
- File-based IPC currently relies on directory ownership, source-group checks, and quarantine behavior; it does not yet enforce signed IPC envelopes, nonce/replay protection, or per-principal rate limiting.

## Recommended Next Security Slice

Highest-value IPC hardening still pending:

- authenticated IPC envelopes with per-principal signing keys
- replay protection via persisted message ids or nonces
- short TTL enforcement on privileged IPC commands
- centralized authorization policy by operation and target resource
- per-principal rate limits for sensitive actions such as `spawn_agent` and task mutation

## Operational Mitigation Checklist

- [ ] Keep `NETBOT_WHATSAPP_WEBHOOK_URL` and runtime credentials outside source control
- [ ] Keep control-plane bootstrap tokens and JWT signing keys outside source control
- [ ] Configure and maintain host mount allowlist with least privilege paths
- [ ] Run `netbot doctor` during setup and after environment changes
- [ ] Review `data/ipc/errors` and alert on repeated malformed payloads
- [ ] Treat `data/ipc/**` as a privileged local control surface and restrict write access to trusted runtime components only
- [ ] Keep non-main groups trigger-gated unless explicitly required otherwise
- [ ] Enforce Linux container runtime usage (`docker`/`podman`) in production
- [ ] Rotate runtime/channel credentials on compromise suspicion
- [ ] Bind API/Web to loopback by default unless intentionally exposed behind HTTPS
- [ ] Monitor structured logs for repeated timeout/retry patterns

## Evidence Mapping

- Security + mount policy tests: `tests/netbot.Infrastructure.Tests/HostMountAllowlistPolicyTests.cs`, `tests/netbot.Infrastructure.Tests/LinuxContainerRunnerTests.cs`, `tests/netbot.Infrastructure.Tests/ProcessContainerRunnerTests.cs`
- IPC authorization and quarantine tests: `tests/netbot.Infrastructure.Tests/IpcProcessorTests.cs`
- Restart safety test: `tests/netbot.Infrastructure.Tests/MessageOrchestratorTests.cs`
