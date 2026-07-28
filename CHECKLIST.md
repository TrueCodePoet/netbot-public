# netbot Implementation Checklist

Last Updated: 2026-03-13

> Historical note: this checklist preserves implementation progress and evidence. Use `README.md`, `docs/local-development.md`, `docs/functional-tests.md`, `docs/control-plane-architecture.md`, `docs/threat-model.md`, and `docs/documentation-maintenance.md` as the current product and operator source of truth.

Status legend:
- [x] Complete
- [~] In Progress
- [ ] Not Started
- [!] Blocked

Source plan: `NETBOT_PORT_PLAN.md`

Runtime migration note:
- The original Agent Framework plan below is retained as historical implementation context.
- Active runtime execution is now the bot-container Copilot SDK bridge, with runtime-engine abstraction preserved for future engines.

---

## 0) Foundation and Governance

- [x] Create .NET 10 solution and project layout (`App`, `Core`, `Infrastructure`, `Runtime.AgentFramework`, `Channels.WhatsApp`, `Tests`)
- [x] Add repository coding standards and architecture guardrails for netbot
- [x] Add baseline CI workflow (restore/build/test)
- [x] Add structured logging baseline and global error handling policy

## 1) Folder and Runtime State Parity (NanoClaw-compatible)

- [x] Ensure runtime directories are created/validated on startup:
  - [x] `groups/`
  - [x] `data/ipc/<group>/messages` (main-group bootstrap path)
  - [x] `data/ipc/<group>/tasks` (main-group bootstrap path)
  - [x] `data/ipc/<group>/input` (main-group bootstrap path)
  - [x] `data/sessions/<group>/` (main-group bootstrap path)
  - [x] `store/`
- [x] Define host-only mount allowlist path and loader (`~/.config/netbot/mount-allowlist.json` equivalent)
- [x] Add startup doctor checks for folder permissions and missing directories

## 2) Core Contracts and Deterministic Boundaries

- [x] Define channel abstractions (`IChannel`, inbound callback envelopes)
- [x] Define runtime abstraction (`IAgentRuntime`) and execution envelopes
- [x] Define queue/scheduler/repository interfaces in `Core`
- [x] Define deterministic error taxonomy for orchestrator/runtime/container paths

## 3) SQLite Storage Backbone (real persistence)

- [x] Implement SQLite migration runner (`schema_migrations`)
- [x] Implement NanoClaw-equivalent tables:
  - [x] `chats`
  - [x] `messages`
  - [x] `scheduled_tasks`
  - [x] `task_run_logs`
  - [x] `router_state`
  - [x] `sessions`
  - [x] `registered_groups`
- [x] Implement repositories/services:
  - [x] chat metadata store/read
  - [x] message store/read (`getNewMessages`, `getMessagesSince` equivalents)
  - [x] router state persistence
  - [x] session persistence by group folder
  - [x] scheduled task CRUD + due task query + run logs
  - [x] registered group CRUD
- [x] Add migration tests and persistence roundtrip tests

## 4) Group Queue and Concurrency Control

- [x] Implement `GroupQueue` with:
  - [x] per-group serialization
  - [x] global max concurrency cap
  - [x] pending message coalescing per group
  - [x] queued task priority over pending message checks
  - [x] bounded retry with backoff for failed message processing
- [x] Add queue tests for ordering, fairness, retry, and shutdown behavior

## 5) IPC Watcher and Authorization

- [x] Implement per-group IPC scanner (`data/ipc/<group>/*`)
- [x] Implement message IPC action with authorization checks
- [x] Implement task IPC actions (`schedule/pause/resume/cancel`) with authorization checks
- [x] Implement group-registration IPC action restricted to main group
- [x] Implement invalid IPC quarantine/error handling path
- [x] Wire IPC watcher processing into live `run` loop
- [x] Add IPC authorization and malformed-payload tests

## 6) Scheduler Loop (real task execution)

- [x] Implement due-task polling loop with configurable interval
- [x] Enqueue due tasks to `GroupQueue`
- [x] Execute task prompt through same runtime/container path as message handling
- [x] Persist task run logs + next run calculation (`cron`/`interval`/`once`)
- [x] Add scheduler tests for due filtering, status transitions, and run logging

## 7) Agent Framework Runtime Integration (no simulation)

- [x] Implement `AgentFrameworkRuntime` in `Runtime.AgentFramework`
- [x] Implement real run + stream turn methods
- [x] Implement session propagation and persistence hooks
- [x] Add runtime readiness/health checks (missing auth/config must fail explicitly)
- [x] Add integration tests proving real runtime path invocation

## 8) Container Agent Runner and Isolation

- [x] Implement container process runner abstraction (`docker`/`podman` command execution on Linux)
- [x] Implement mount builder with per-group isolation and allowlist enforcement
- [x] Implement secure secret handoff (stdin/env only; no secret file mounts)
- [x] Implement streaming output parser and result forwarding
- [x] Implement timeout + idle close behavior
- [x] Implement process registration hooks for queue lifecycle control
- [x] Enforce container isolation guard in live runtime execution path
- [x] Add security tests for mount policy and namespace boundaries
- [x] Implement bot-container execution path (`NETBOT_BOT_CONTAINER_IMAGE`): agent-runner runs inside container, request via stdin, `AgentRunResult` JSON via stdout

## 9) WhatsApp Channel Port

- [x] Implement WhatsApp adapter:
  - [x] connect/reconnect lifecycle (webhook connectivity check + explicit connect/disconnect state)
  - [x] inbound message translation and metadata capture
  - [x] outbound send with assistant prefix semantics
  - [x] typing indicator support (optional webhook path)
  - [x] group metadata sync
- [x] Wire channel to DB message/chat metadata persistence
- [x] Add channel contract tests and controlled integration tests

## 10) Orchestrator Message Loop

- [x] Implement startup state load (`lastTimestamp`, per-group cursor, sessions, registered groups)
- [x] Implement message polling/query pipeline
- [x] Implement per-group trigger logic and main-group bypass logic
- [x] Implement prompt formatting and outbound formatting parity
- [x] Implement queue wiring and processGroupMessages flow
- [x] Implement cursor rollback semantics on failed processing
- [x] Add end-to-end orchestrator tests (ingest -> queue -> runtime -> outbound)

## 11) CLI Surface (operator essentials)

- [x] Implement `netbot setup`
- [x] Implement `netbot status`
- [x] Implement `netbot doctor`
- [x] Implement `netbot send`
- [x] Implement `netbot schedule`
- [x] Implement `netbot groups list/register`
- [x] Implement `netbot tasks list/pause/resume/cancel`
- [x] Implement `netbot run` (start orchestrator)
- [x] Implement deterministic JSON output mode for operational commands

## 12) Security Hardening

- [x] Validate all IPC operations against source group identity
- [x] Validate all additional mounts against allowlist + blocked patterns
- [x] Enforce read-only defaults for non-main group mounts
- [x] Ensure no cross-group session leakage paths exist
- [x] Ensure bot messages are excluded from reprocessing paths
- [x] Add threat-model notes and mitigation checklist in docs

## 13) Observability and Recovery

- [x] Add structured logs for queue/runtime/channel/scheduler/container events
- [x] Add correlation IDs for task and message execution flows
- [x] Add dead-letter/quarantine handling for malformed IPC files
- [x] Add restart safety tests (state load/resume behavior)
- [x] Implement singleton process lock (`ProcessLockFile`): PID file at `data/netbot.pid`, live-PID + start-time recycle detection, auto-clears stale locks, `--force` override; prevents two `netbot run` instances sharing the same data directory

## 14) CI and Quality Gates

- [x] Add CI gate `G1` unit (queue, routing, validation, policy)
- [x] Add CI gate `G2` storage/migrations
- [x] Add CI gate `G3` integration (orchestrator/runtime/container)
- [x] Add CI gate `G4` channel integration
- [x] Add CI gate `G5` security isolation checks
- [x] Add coverage and flakiness thresholds

## 15) Definition of Done Validation

- [x] WhatsApp -> SQLite -> GroupQueue -> Agent Framework -> response path verified end-to-end
- [x] Scheduled task execution path verified end-to-end
- [x] Per-group filesystem and IPC isolation verified by tests
- [x] Runtime path uses Agent Framework only (no simulation shims)
- [x] CLI operations cover setup, run, health, and recovery flows

---

## Suggested First Sprint (Execution Order)

- [x] Sprint Item 1: Sections 0 + 1 + 2
- [x] Sprint Item 2: Section 3
- [x] Sprint Item 3: Sections 4 + 5 + 6
- [x] Sprint Item 4: Sections 7 + 8
- [x] Sprint Item 5: Sections 9 + 10
- [x] Sprint Item 6: Sections 11 + 12 + 13 + 14
- [x] Sprint Item 7: Section 15 sign-off

---

## Operator Smoke Evidence (2026-02-17)

- [x] `dotnet run --project src/netbot.App -- setup --json`
  - Result: exit code `0`
  - Evidence: database path returned; `whatsAppConnectivity=false` with expected DNS failure for `example.invalid`

- [x] `dotnet run --project src/netbot.App -- schedule --group-folder main --chat-jid main@g.us --prompt "operator smoke task" --type interval --value 60000`
  - Result: exit code `0`
  - Evidence: task created (`task-1771352712655-1ded8f10eb6`)

- [x] `dotnet run --project src/netbot.App -- status --json`
  - Result: exit code `0`
  - Evidence: status payload emitted successfully (counts + timestamp)

- [x] `dotnet run --project src/netbot.App -- doctor --json`
  - Result: exit code `0`
  - Evidence: required directories exist and are writable; webhook configured; runtime URL readiness reported

- [x] `dotnet run --project src/netbot.App -- tasks list --json`
  - Result: exit code `0`
  - Evidence: scheduled task appears with `status=active` and valid `nextRun`

- [x] Cleanup: `dotnet run --project src/netbot.App -- tasks cancel --id task-1771352712655-1ded8f10eb6`
  - Result: exit code `0`
  - Evidence: temporary smoke task removed

---

## 16) Docker Deploy Infrastructure

- [x] **Multi-stage `Dockerfile` (host)** — SDK stage compiles self-contained `linux-x64` binary; `dotnet/runtime-deps:10.0` runtime stage (~196 MB); `NETBOT_DATA_DIR=/data`; port 5057
- [x] **`containers/bot/Dockerfile`** — `node:22-bookworm-slim`, Docker CLI, python3, tsx, non-root `agent` user
- [x] **`containers/skills/Dockerfile`** — `dotnet/sdk:10.0`, python3, Node/tsx, non-root `skill` user
- [x] **`.dockerignore`** — excludes `bin/`, `obj/`, `tests/`, `functional/`, `docs/`, data dirs
- [x] **`docker-compose.template.yml`** — three-service compose: `netbot` host + `netbot-bot` + `netbot-skills`; named volume `netbot-data`; `NETBOT_SUBAGENT_MEMORY_LIMIT`/`NETBOT_SUBAGENT_CPU_LIMIT` wired in
- [x] **`scripts/deploy.ps1`** — computes version, builds all 3 images, generates `dist/docker-compose.yml` + `dist/version.txt`, optional `--push` to registry
- [x] **`scripts/version.ps1`** — derives version from latest git tag; falls back to `YYYY.MM.DD-dev` on dirty tree
- [x] **`<AssemblyName>netbot</AssemblyName>`** — published binary named `netbot` to match Dockerfile `ENTRYPOINT`
- [x] **Container smoke test** — `docker run` exits 0, `status` output verified
- [x] **Live deploy dry-run** — `deploy.ps1 -Version "2026.02.19-r1"` builds from cache, writes `dist/`
- [x] **`docs/release-checklist.md`** — 9-step operator runbook: tag → build → push → deploy → health → rollback
- [x] **`docs/local-development.md`** — four local dev paths, test commands, folder layout, IPC debugging
- [x] **`README.md` deploy section** — self-hosting quick-start, env vars table, version scheme

## 17) Multi-Agent IPC

- [x] **`RegisteredGroup` sub-agent fields** — `ParentFolder`, `IsEphemeral`, `AgentSessionId` (optional trailing params)
- [x] **SQLite migration `003_sub_agents`** — `parent_folder`, `is_ephemeral`, `agent_session_id` columns added
- [x] **`DeleteRegisteredGroupAsync`** — added to `INetbotStore` + `SqliteNetbotStore`
- [x] **`IpcTaskRequest` spawn/result fields** — `SpawnName`, `SpawnPrompt`, `SpawnSessionId`, `ResultText`, `ResultSessionId`
- [x] **`spawn_agent` IPC handler** — `IpcProcessor.ProcessSpawnAgentAsync`: creates sub-folder on disk, copies parent `CLAUDE.md`, registers ephemeral group with pinned container images, stores synthetic inbound message, wakes group queue

## 18) Copilot SDK Cutover Completion

- [x] Harden runtime readiness diagnostics so placeholder/invalid Copilot credentials fail with actionable errors
- [x] Add regression coverage for migration bugs:
  - [x] published executable name resolution (`netbot.exe` and `netbot.App.exe`)
  - [x] case-insensitive bot-runtime request deserialization
  - [x] agent-runner structured stdout passthrough without duplicate fallback output
- [x] Add a channel-backed end-to-end integration test that exercises the new bot-container bridge path
- [x] Remove remaining AF-era compatibility residue from active runtime code paths and doctor field names
- [x] **`report_result` IPC handler** — `IpcProcessor.ProcessReportResultAsync`: delivers result to parent as synthetic message, wakes parent queue, deletes ephemeral registration
- [x] **Session-scoped image pinning** — `BuildPinnedContainerConfigJson()` freezes `NETBOT_CONTAINER_IMAGE`+`NETBOT_SKILL_CONTAINER_IMAGE` per sub-agent at spawn time
- [x] **Sub-agent resource limits** — `LinuxContainerRunRequest.MemoryLimit`/`CpuLimit`; `ContainerIsolationRuntime` applies `NETBOT_SUBAGENT_MEMORY_LIMIT`/`NETBOT_SUBAGENT_CPU_LIMIT` for `sub-*` groups
- [x] **`containers/bot/mcp-tools/`** — `spawn-agent.ts`, `report-result.ts`, `send-to-agent.ts`: IPC file-bus CLI tools for use inside bot containers
- [x] **`Program.cs` wiring** — `IpcProcessor` receives `rootPath` + `onGroupFolderReady: folder => queue.EnqueueMessageCheck(folder)`
- [x] **Tests** — 3 new `IpcProcessorTests`: `SpawnAgent_CreatesEphemeralGroupAndStoresMessage`, `ReportResult_DeliversToParentAndCleansUp`, `SpawnAgent_InheritsClaude_md_FromParent`; 78 total tests pass (14 Core + 57 Infrastructure + 7 Integration)

## 19) Runtime Lifecycle Hardening and Closure

- [x] Add explicit runtime session lifecycle CLI surface: `runtime status`, `runtime session status`, `runtime session reset`, `runtime session new`
- [x] Normalize runtime stream event handling behind shared executor logic used by both orchestrator and scheduler
- [x] Extract shared workspace prompt composition to remove drift between message and scheduled-task execution
- [x] Add process-level CLI regression coverage for runtime status and runtime session commands
- [x] Add opt-in live runtime CLI harness for credentialed session persistence validation
- [x] Fix functional workflow executable resolution (`netbot.exe` and `netbot.App.exe`)
- [x] Pin `NETBOT_DATA_DIR` in integration and functional subprocesses so validation does not inherit stale shell state
- [x] Run real credentialed runtime CLI E2E and confirm session persistence reuse against the bot-container Copilot SDK bridge
- [x] Fix live runtime container pathing so guard-off mode, writable session mounts, and namespace checks are consistent with persisted-session execution

## 20) Channel Protocol V2 Rollout

Source plan: `docs/channel-skill-architecture.md`

- [x] Step 1 — add Version 2 core channel contracts and namespaced capability constants in `netbot.Core`
- [x] Step 2 — teach `ChannelIpcBridge` dual Version 1 / Version 2 routing, receipt draining, and staged outbound asset publishing
- [x] Step 3 — upgrade `channels/discord-ts` to protocol 2 with live replace, delivery receipts, and outbound asset upload
- [x] Update operator docs to reflect the current channel stack and to document local application-pool start, stop, and restart flows
- [x] Add staged asset retention and cleanup after delivery or timeout
- [x] Wire richer orchestrator/runtime call sites to emit Version 2 live activity and asset publish requests

## 21) Operator Lifecycle Scripts

- [x] `scripts/restart-local-public.ps1` — recycle `netbot.Api`, `netbot.Web`, `netbot.App`, rebuild/restart Discord sidecar when configured, and wait for health checks
- [x] `scripts/start-local-public.ps1` — operator start entrypoint for the same known-good local public stack shape
- [x] `scripts/stop-local-public.ps1` — operator stop entrypoint that shuts down the three local application pools, removes `netbot-channel-*` containers, and clears stale channel status files

---

## Operator Smoke Evidence (2026-03-11)

- [x] `dotnet test .\netbot.slnx -v minimal`
  - Result: exit code `0`
  - Evidence: `149` tests passed, `0` failed

- [x] `powershell -ExecutionPolicy Bypass -File .\functional\smoke\run.ps1`
  - Result: exit code `0`
  - Evidence: artifact summary written to `build/functional-smoke/SUMMARY.md`; published executable resolved as `netbot.exe`; 2 skill files discovered and validated; dotnet skill run succeeded

- [x] Operator CLI soak: `runtime status --json`, `runtime session status --group-folder alpha --json`, `runtime session reset --group-folder alpha --json`
  - Result: `runtime status` returned the expected missing-credential runtime state; session status/reset/status returned the expected JSON shape and created a clean session directory under `build/operator-soak/data/sessions/alpha`
  - Evidence: freshly validated against the published executable and covered by `RuntimeCliCommandTests`

- [x] Live runtime CLI soak (`RuntimeCliLiveTests` / real `runtime turn`)
  - Result: exit code `0`
  - Evidence: `dotnet test .\tests\netbot.Integration.Tests\ --filter "FullyQualifiedName~RuntimeCliLiveTests" -v minimal` passed after exporting a real GitHub token in the active shell

## 18) Agent Workspace Files

- [x] **`IWorkspaceContextLoader` + `WorkspaceContextLoader`** — `LoadAsync(groupFolder, isScheduledTask)` → `WorkspaceContextResult`; loads AGENTS.md, SOUL.md, IDENTITY.md, USER.md, TOOLS.md, BOOTSTRAP.md (one-shot delete), HEARTBEAT.md (scheduled-only), daily memory files; 20 000-char per-file truncation
- [x] **`BuildWorkspacePreamble`** — platform capabilities header + skills manifest `<available_skills>` XML block + workspace files injected as preamble before `<messages>` block every turn
- [x] **`RuntimeFoldersBootstrapper.SeedGroupWorkspaceAsync`** — seeds AGENTS.md, SOUL.md, IDENTITY.md, USER.md, TOOLS.md, memory/ for new groups
- [x] **Orchestrator + Scheduler wiring** — `MessageOrchestrator` and `TaskSchedulerRunner` load workspace context and skill manifest per group turn
- [x] **Tests** — 15 new tests; workspace file loading, truncation, SOUL persona, BOOTSTRAP one-shot, HEARTBEAT gating, memory injection, seeding

## 19) Tools & Skills / Multi-Agent Execution

- [x] **Per-group skill loading** — `SkillDefinitionLoader.LoadValidDefinitionsAsync(rootPath, groupFolder?)` merges global `{rootPath}/skills/` + per-group `{rootPath}/groups/{groupFolder}/skills/`; missing per-group dir is a no-op
- [x] **`ISkillPromptAugmentor` interface** — `AugmentPromptAsync` and `GetSkillManifestAsync` updated with optional `string? groupFolder = null` parameter
- [x] **`AutoSkillPromptAugmentor`** — per-folder TTL cache (keyed by groupFolder); threads `groupFolder` to `SkillDefinitionLoader`; impl matches updated interface

## 20) Copilot SDK Runtime Migration

Source plan: `COPILOT_SDK_RUNTIME_MIGRATION_PLAN.md`

- [x] **Migration source-of-truth plan** — added `COPILOT_SDK_RUNTIME_MIGRATION_PLAN.md`
- [x] **Concrete bridge design doc** — add `COPILOT_SDK_BRIDGE_DESIGN.md` describing host/container/runtime boundaries
- [x] **Phase 1 engine-neutral selection scaffolding** — add runtime engine selection types (`RuntimeEngineKind`, `RuntimeSelectionContext`, `RuntimeSelectionDecision`, `IRuntimeSelectionPolicy`) and default `DeterministicRuntimeSelectionPolicy`
- [x] **Runtime selection wiring** — `ContainerIsolationRuntime` now resolves an engine decision before choosing host vs bot-container execution
- [x] **Bridge-mode env surface** — bot container now receives `NETBOT_RUNTIME_ENGINE` and `NETBOT_RUNTIME_BRIDGE_MODE` in addition to legacy compatibility env vars
- [x] **Selection policy tests** — add deterministic tests covering host AF, proxy AF, direct OpenAI, and explicit Copilot SDK selection

### Remaining migration execution

- [x] **Phase 2 canonical runtime bridge** — bot turns now execute through the canonical .NET bot-runtime bridge entrypoint (`/agent-runtime/netbot-bot-runtime`) with `turn` and `describe` commands instead of the legacy in-container split
- [x] **Phase 3 Copilot SDK adapter** — `CopilotSdkEngineAdapter` now lives inside the bot container bridge with adapter registry plumbing and reserved `claude-cli` registration for future adapters
- [x] **Session lifecycle support** — host CLI `runtime session status|reset|new` is backed by bridge-side session metadata persistence (`bridge-session.json`) so create/resume/reset/new-session behavior is explicit and inspectable per group
- [ ] **Streaming normalization** — emit structured runtime deltas and tool events from the bridge; wire equivalent streaming into scheduler execution
- [ ] **Unified permission pipeline** — route SDK permission requests and netbot-owned custom tool approvals through one netbot policy path
- [x] **Runtime health + doctor** — `runtime status`/`doctor` now include group-aware engine, bridge mode, model, session directory, capability source/list, support flag, and bridge health diagnostics via the bridge `describe` contract
- [ ] **Capability truth by adapter** — replace environment-heuristic capability labeling with adapter-reported runtime capabilities
- [x] **Retire obsolete runtime paths** — removed the obsolete `netbot.Runtime.AgentFramework` project/output tree and old direct AF proxy path; retained `functional/runtime-service-openai` as an optional local OpenAI-compatible provider for BYOK testing
- [x] **Engine registry / future adapters** — runtime overrides and the bridge adapter registry now reserve `claude-cli` without changing orchestrator/container contracts

### Still-missing adjacent functionality to keep in scope

- [ ] **Scheduled-task streaming parity** — `TaskSchedulerRunner` should use the same structured streaming path as messages
- [x] **Per-group runtime/model configuration** — `groups runtime show|set` now manages explicit per-group engine, model, and bot-runtime image overrides through `ContainerConfigJson`
- [ ] **Conversation compaction strategy** — compact long-lived sessions without losing group context
- [ ] **Inline runtime controls** — `:model`, `:think`, `/models`, and related directives
- [ ] **Attachment/media ingress** — stage images, voice notes, and files into the workspace/runtime path
- [x] **GroupFolder threading** — `MessageOrchestrator` and `TaskSchedulerRunner` pass `groupFolder` to both `GetSkillManifestAsync` and `AugmentPromptAsync`
- [x] **mcp-tools in bot container** — `containers/bot/Dockerfile` copies `mcp-tools/` to `/agent-tools/` so `tsx /agent-tools/spawn-agent.ts`, `send-to-agent.ts`, `report-result.ts` are available in the agent sandbox
- [x] **`send_to_agent` IPC handler** — `IpcProcessor.ProcessTaskAsync` dispatches `case "send_to_agent"` → `ProcessSendToAgentAsync`; resolves target folder → JID, stores synthetic inbound message, wakes target queue via `onGroupFolderReady`
- [x] **`send-to-agent.ts` fixed** — rewrote to write a `send_to_agent` task to the SOURCE group's `tasks/` IPC dir (was incorrectly writing a `message` to the target's messages dir, which routed to the outbound channel layer)
- [x] **Default TOOLS.md** — `RuntimeFoldersBootstrapper.DefaultToolsMd()` documents all three agent-to-agent tools with exact invocation examples
- [x] **Tests** — 6 new tests: 3 `SkillDefinitionLoaderTests` (per-group merge, global-only, missing dir), 3 `IpcProcessorTests` (send_to_agent delivers + wakes, not-found no-op, missing-fields no-op); 119 total (14 Core + 85 Infrastructure + 20 Integration)

## 20) Autonomous Multi-Agent Execution Parity

- [x] **Gap A — Skill scripts mountable & executable inside bot container**
  - `ContainerIsolationRuntime.RunAgentInContainerAsync` mounts `{rootPath}/skills/` → `/workspace/skills` (ReadOnly), in addition to the existing per-group mount
  - `SkillExecutionRuntimeDecorator` replaced global cache with per-folder `Dictionary<string, (Skills, ExpiresAt)>` keyed by `groupFolder`; `PrepareRequestAsync` threads `request.GroupFolder` into `GetSkillDefinitionsAsync`
  - `RuntimeFoldersBootstrapper.DefaultToolsMd()` expanded with "## Skill Execution" section documenting `/workspace/skills/<skillName>/` and `/workspace/groups/<folder>/skills/<skillName>/` paths; stubs for `check-agent-status.ts` and `notify-parent.ts`

- [x] **Gap B — Named persistent agents CLI (`netbot agents`)**
  - `Program.cs`: `case "agents"` added to command switch; `HandleAgentsAsync` implements `list`, `add`, `delete` sub-commands
  - `add`: registers non-ephemeral `RegisteredGroup` with `AgentSessionId="named-agent"` marker; calls `EnsureGroupRuntimeFoldersAsync` (seeds workspace); optionally writes persona to `SOUL.md`
  - `list`: filters by `AgentSessionId == "named-agent"` to avoid showing ephemeral sub-agent GUIDs
  - `delete`: removes registration by `{folder}@netbot-agent` JID; workspace files retained

- [x] **Gap C — Task lifecycle tooling (status polling + non-destructive notification)**
  - `containers/bot/agent-runner/index.mjs`: writes `status.json` to `/workspace/groups/{groupFolder}/status.json` at turn start (`busy:true`) and turn end/error (`busy:false`)
  - `containers/bot/mcp-tools/check-agent-status.ts`: reads `status.json` from `NETBOT_DATA_DIR/groups/<folder>/status.json`; returns `{ ok, folder, status, busy, lastUpdated }`; treats missing file as idle
  - `containers/bot/mcp-tools/notify-parent.ts`: writes `notify_parent` IPC task; like `report-result.ts` but does NOT self-destruct — safe for persistent named agents to send progress/completion
  - `IpcProcessor.cs`: added `case "notify_parent"` → `ProcessNotifyParentAsync`; delivers message to parent group without deleting the source agent registration

- [x] **Tests** — 3 new tests: 2 `IpcProcessorTests` (`NotifyParent_DeliversMessageToParentWithoutCleanup`, `NotifyParent_NoOpsWhenSourceHasNoParent`), 1 `SkillExecutionRuntimeDecoratorTests` (`UsesGroupFolderSpecificSkillCache`); 122 total (14 Core + 87 Infrastructure + 21 Integration); fixed `DefinitionOfDoneValidationTests.Cleanup` retry backoff for SQLite WAL lock on Windows parallel runs

## 21) Discord Multi-Agent Functional Test

- [x] **`ContainerIsolationRuntime` env + mount fix** — mcp-tools now receive `NETBOT_DATA_DIR`, `NETBOT_GROUP_FOLDER`, `NETBOT_SKILLS_DIR` inside bot containers; IPC tasks dir (`data/ipc/<folder>/tasks/`) mounted rw within group namespace; main group gets ro `/workspace/groups/` all-groups mount for cross-folder `check-agent-status.ts` reads; skills mount moved inside group namespace for sub-agents
- [x] **`DefaultToolsMd()` updated** — skill path now uses `$NETBOT_SKILLS_DIR/<name>/` env var (works for both main and sub-agent containers); `notify-parent.ts` doc corrected to `--message` flag
- [x] **`functional/llm-discord-multi-agent/`** — `README.md`, `.env.example`, `run.ps1` with manual and `-Auto` Discord REST API modes; `-DiagnoseEnv` flag prints resolved container env/mounts; seeds orchestrator `SOUL.md` with multi-agent delegation instructions

## 22) Functional Test Parity — Workspace Files, OpenClaw Skills, Agents CLI

- [x] **`functional/llm/run.ps1` workspace seeding** — seeds `SOUL.md`, `AGENTS.md`, `USER.md`, `IDENTITY.md`, `TOOLS.md` into `groups/main/` before runtime turn; runtime turn now uses `--group-folder main --chat-jid main@g.us` so `WorkspaceContextLoader` exercises the full workspace preamble pipeline end-to-end
- [x] **`functional/llm/run-true-workflow.ps1` workspace seeding + agents CLI** — seeds full workspace file set for `main` group before turns; adds `agents add / list / delete` parity test: creates named agent, verifies listing, verifies `SOUL.md` seeded on add, verifies clean delete; failure throws with structured summary
- [x] **`functional/llm/run-skills-llm-workflow.ps1` expanded** — seeds workspace files for `main` group; seeds per-group skill (`groups/main/skills/local-info/SKILL.md`) to validate §19 per-folder skill merge; expands OpenClaw import list from 12 → 13 (adds `summarize`), minimum guard from 6 → 8; adds `skills explain` step asserting `healthcheck` OpenClaw skill is auto-selected; adds `skills list --group-folder main` step asserting `local-info` per-group skill present; adds `agents add / list / delete` CLI parity test; all new steps produce named output JSON and contribute to SUMMARY.md
- [x] **`functional/llm/README.md` updated** — documents "What each workflow validates" table for all three workflows; documents all 13 OpenClaw skills with category and bin requirements; documents all new output artifact files (09–13)


## 23) Workspace IO Parity — MEMORY.md, Sub-Agent Filtering, Extra-MD Scan, IO Tools

**Source:** OpenClaw `workspace.ts` + `pi-tools.read.ts` deep-dive; gap: netbot loaded only 5 core files, missed `MEMORY.md`, lacked IO tools and sub-agent filtering.

### WorkspaceContextLoader (`src/netbot.Infrastructure/Workspace/WorkspaceContextLoader.cs`)

- [x] **`MEMORY.md` durable flat-file slot** — `TryLoadMemoryFileAsync()` mirrors OpenClaw's `resolveMemoryBootstrapEntries()`: checks `MEMORY.md` then `memory.md` (case-insensitive alias), deduplicates on case-insensitive file systems, injects after dated daily memory files. Sub-agents are excluded.
- [x] **Sub-agent filtering** — `isSubAgent` parameter added to `LoadAsync`; when true only `AGENTS.md` + `TOOLS.md` are returned (`SubAgentAllowList`), matching OpenClaw's `SUBAGENT_BOOTSTRAP_ALLOWLIST = {AGENTS.md, TOOLS.md}`; BOOTSTRAP.md is not consumed/deleted; `HasSoulFile` is always false for sub-agents; extra scan is skipped.
- [x] **Extra `.md` file scan** — `ScanExtraFiles` (default `true`): after fixed slots, scans group workspace root for all `*.md` files not in `ReservedFileNames`; sorts alphabetically; injects as supplemental context; this is netbot's platform-injection equivalent of OpenClaw's agent-driven IO tool pattern (BOOTSTRAP.md instructs agent to `read RULES.md`, etc.). Files like `RULES.md`, `DECISION_OS.md`, `PROMPTS.md`, `SOURCES.md`, `quality_bar.md` are now auto-loaded.
- [x] **`IWorkspaceContextLoader.LoadAsync` signature** — added `bool isSubAgent = false` parameter (default preserves backwards compatibility); updated XML docs.
- [x] **`MessageOrchestrator`** — detects sub-agent JIDs (suffix `@sub-agent`) and passes `isSubAgent: true`; fixes positional `CancellationToken` arg to named `cancellationToken:`.
- [x] **`TaskSchedulerRunner`** — fixed positional `CancellationToken` arg to named `cancellationToken:`.

### `WorkspaceContextLoader` constructor

- [x] Added `bool scanExtraFiles = true` constructor parameter; exposes `ScanExtraFiles` property.

### IO MCP Tools (`containers/bot/mcp-tools/`)

- [x] **`read-file.ts`** — reads a file at `{sandbox}/{relativePath}` (sandbox = `$NETBOT_DATA_DIR/groups/$NETBOT_GROUP_FOLDER/`); path-traversal guard; outputs `{ ok, path, content, size }` JSON; equivalent to OpenClaw's `createReadTool`.
- [x] **`write-file.ts`** — writes content (from `--content` arg or stdin) to a sandbox-scoped path; creates parent dirs; outputs `{ ok, path, size }` JSON; equivalent to OpenClaw's `createWriteTool`.
- [x] **`list-dir.ts`** — lists a sandbox-scoped directory; skips hidden files; outputs `{ ok, path, entries[] }` JSON with `name`/`type`/`size` per entry; enables agent discovery of custom workspace files.

### Tests

- [x] 10 new `WorkspaceContextLoaderTests` covering: `MEMORY.md` loading, `memory.md` alias, MEMORY.md excluded for sub-agents, sub-agent allowlist filtering, bootstrap not consumed for sub-agent, `HasSoulFile=false` for sub-agent, extra files loaded alphabetically, no duplicates for reserved names, extra scan skipped when `scanExtraFiles=false`, extra files not loaded for sub-agents.
- [x] Total: **132 tests passing** (up from 122)

### Architecture note

OpenClaw's `MEMORY.md` file and the 5 core files are platform-injected (fixed list). Additional files (RULES.md, DECISION_OS.md, etc.) are read **by the agent** at runtime using `createReadTool` — the BOOTSTRAP.md/SOUL.md contains instructions like "read RULES.md now". netbot mirrors this with the `ScanExtraFiles` platform-injection approach (simpler, no IO tool round-trip needed). The IO tools (`read-file`, `write-file`, `list-dir`) are placed at `/agent-tools/` for capable runtimes that support agent-driven tool calling.

