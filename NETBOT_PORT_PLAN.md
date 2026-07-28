# netbot NanoClaw Port Plan (.NET 10 runtime bridge)

Last Updated: 2026-02-16

Runtime migration note (2026-03-11):

- The original plan below documents the initial port from NanoClaw and is kept as historical architecture context.
- Active runtime execution has moved from Agent Framework-specific hosting to the bot-container Copilot SDK bridge.
- Runtime selection remains engine-oriented so future work can add Claude CLI or other engines without reworking the orchestrator/container boundary.

## Goal

Build `netbot` as a **full-working** .NET 10 port of NanoClaw’s core behavior:

- Keep NanoClaw’s small-system architecture (single orchestrator process + SQLite + queue + Linux containerized agent runtime)
- Preserve NanoClaw-compatible folder/state model (`groups`, `data`, `store`, IPC namespaces)
- Use **Microsoft Agent Framework** for agent execution and tool invocation (no simulated runtime paths)
- Apply netClaw-quality guardrails: deterministic behavior, explicit policies, strong tests, CI gates

This is a separate product from `netClaw` and should stay lean.

---

## Scope Definition

## In Scope (Phase target)

1. Channel I/O baseline (WhatsApp first)
2. Message ingest + persistence + per-group processing
3. Linux container-isolated agent execution using Agent Framework (`docker`/`podman`)
4. IPC task/message bridge
5. Scheduled task execution
6. Group registration and trigger-gated routing
7. Real operational CLI commands for setup/status/doctor/send/schedule

## Out of Scope (initially)

- Multi-channel expansion (Telegram/Slack/etc.) before WhatsApp baseline is solid
- Plugin ecosystem and extension contracts from full OpenClaw port
- Full OpenClaw parity surface from `netClaw`

---

## Architecture Principles

1. **Real execution only**: no stub agent outputs, no fake container responses.
2. **Small by default**: avoid introducing abstractions not needed by NanoClaw behavior.
3. **Determinism where it matters**:
   - stable queue semantics,
   - explicit retry/backoff,
   - canonical persistence updates,
   - structured errors.
4. **Isolation over allowlist-only controls**:
  - Linux containers as runtime boundary (`docker`/`podman`),
   - per-group mount namespace,
   - per-group IPC namespace.
5. **Agent Framework first**:
   - all agent turn execution through AF runtime adapter,
   - no custom ad-hoc LLM harness duplication.

---

## NanoClaw → netbot Component Mapping

| NanoClaw TS | Behavior | netbot (.NET 10) Replacement |
|---|---|---|
| `src/index.ts` | orchestrator loop, state cursors, queue wiring | `src/netbot.App/Program.cs` + `src/netbot.Core/Orchestration/MessageLoopService.cs` |
| `src/container-runner.ts` | Linux container spawn (`docker`/`podman`), mount policy, stream parsing | `src/netbot.Infrastructure/Containers/ContainerAgentRunner.cs` |
| `src/group-queue.ts` | per-group serial queue + global concurrency | `src/netbot.Core/Queue/GroupQueue.cs` |
| `src/task-scheduler.ts` | due task polling and execution | `src/netbot.Core/Scheduling/TaskSchedulerService.cs` |
| `src/db.ts` | SQLite schema + state/task/message APIs | `src/netbot.Infrastructure/Storage/SqliteStore.cs` (+ repository interfaces) |
| `src/ipc.ts` | per-group IPC messages/tasks + auth checks | `src/netbot.Core/Ipc/IpcWatcherService.cs` |
| `src/router.ts` | formatting + outbound routing | `src/netbot.Core/Routing/MessageFormatter.cs` + `OutboundRouter.cs` |
| `src/channels/whatsapp.ts` | WA connection/send/typing/sync | `src/netbot.Channels.WhatsApp/WhatsAppChannel.cs` |

---

## Proposed netbot Folder Structure

```text
netbot/
  NETBOT_PORT_PLAN.md
  CHECKLIST.md
  src/
    netbot.App/                     # CLI host + DI + app lifecycle
    netbot.Core/                    # Orchestration, queue, scheduling, routing, policies, contracts
    netbot.Infrastructure/          # SQLite, file system, process/container, IPC, env/config
    netbot.Runtime.AgentFramework/  # Agent Framework runtime adapter
    netbot.Channels.WhatsApp/       # WhatsApp channel adapter
  tests/
    netbot.Core.Tests/
    netbot.Infrastructure.Tests/
    netbot.Integration.Tests/
```

Runtime data compatibility targets:

```text
netbot/
  groups/                 # per-group workspace + CLAUDE.md equivalent memory files
  data/
    ipc/<group>/          # per-group messages/tasks/input namespace
    sessions/<group>/     # per-group AF session metadata
  store/
    messages.db           # chats/messages/tasks/router_state/registered_groups
```

---

## Agent Framework Integration Design

## Runtime Contract

Define one runtime contract in core:

- `IAgentRuntime.RunTurnAsync(...)`
- `IAgentRuntime.StreamTurnAsync(...)`

Implement only:

- `AgentFrameworkRuntime : IAgentRuntime`

No alternate runtime in netbot v1.

## Execution Path

1. `MessageLoopService` collects pending group messages.
2. `MessageFormatter` builds prompt payload (NanoClaw-compatible semantics).
3. `ContainerAgentRunner` starts container process and injects input envelope.
4. Container runner calls Agent Framework runtime for turn execution.
5. Streamed outputs are forwarded to channel in real-time.
6. Session ID updates are persisted per group.

## Non-simulation Rule

- Any missing dependency/environment should produce explicit error and surfaced health failure.
- Never substitute with synthetic success output.

---

## Data and Schema Plan (SQLite)

Start with NanoClaw-equivalent tables:

- `chats`
- `messages`
- `scheduled_tasks`
- `task_run_logs`
- `router_state`
- `sessions`
- `registered_groups`

Add migration/version tracking table:

- `schema_migrations`

All writes should be idempotent where applicable (`INSERT OR REPLACE` equivalent behavior in SQL).

---

## Security and Isolation Plan

1. Enforce per-group IPC directories (`data/ipc/<group>`).
2. Enforce per-group container mount scope:
   - group folder always RW for that group,
   - global/read-only mount policy for shared memory where needed,
   - validated additional mounts from host-only allowlist file.
3. Never mount secret files into containers.
4. Pass secrets via process environment or secure stdin payload only.
5. Validate `targetJid` authorization for IPC task/message actions.

---

## Delivery Phases

## Phase 0 — Bootstrap skeleton

- Create solution + projects + references
- Add DI, config loading, logging, cancellation/shutdown path
- Add baseline test projects

**Acceptance:** `dotnet build` and minimal host start/stop test pass.

## Phase 1 — Storage and state backbone

- Implement SQLite schema and repositories
- Implement router state/session/group persistence
- Implement chat/message ingestion APIs

**Acceptance:** schema migration test + persistence roundtrip tests pass.

## Phase 2 — Queue, IPC, scheduler core

- Implement `GroupQueue` with per-group serialization + global concurrency cap
- Implement IPC watcher with per-group namespace authorization
- Implement scheduled task polling and run logging

**Acceptance:** deterministic queue tests + IPC auth tests + scheduler due-task tests pass.

## Phase 3 — Agent runtime and container runner

- Implement `AgentFrameworkRuntime`
- Implement `ContainerAgentRunner` with mount policy and streaming output handling
- Implement real session ID persistence updates

**Acceptance:** integration test executes a real AF-backed turn path end-to-end (no stubs in production code path).

## Phase 4 — WhatsApp channel + orchestrator loop

- Implement WhatsApp channel adapter (connect/send/typing/basic metadata sync)
- Implement message loop wiring to queue + runtime + outbound send
- Implement trigger behavior and main-group bypass behavior

**Acceptance:** controlled integration run can ingest/store/respond to messages with real runtime output.

## Phase 5 — Operator CLI and hardening

- Commands: `setup`, `status`, `doctor`, `groups`, `tasks`, `send-test`
- Structured diagnostics for DB, channel, container runtime, AF readiness
- Retry/backoff/error taxonomy hardening

**Acceptance:** CLI operational flows work locally and produce deterministic diagnostics.

---

## CI Gate Plan

- `G1 Unit`: queue, scheduler, routing, validation, policy
- `G2 Storage`: SQLite migrations + repository roundtrip
- `G3 Integration`: orchestrator + container runner + runtime flow
- `G4 Channel`: WhatsApp adapter contract/integration checks
- `G5 Security`: mount and IPC authorization tests

CI should fail on any gate failure.

---

## Definition of Done (netbot v1)

1. WhatsApp → SQLite → GroupQueue → Agent Framework → outbound response works end-to-end.
2. Scheduled tasks execute through same runtime path and can send results.
3. Per-group isolation model is enforced in mounts and IPC authorization.
4. No simulation shortcuts in runtime/container execution paths.
5. CLI provides enough operational controls to run, debug, and recover the system.

---

## Initial Build Order (recommended)

1. Phase 0 + Phase 1 first
2. Then Phase 2 (queue/IPC/scheduler)
3. Then Phase 3 (AF + containers)
4. Then Phase 4 (channel)
5. Finish with Phase 5 hardening and CI gates

This keeps the foundation stable before channel/runtime complexity is added.
