# netbot Copilot SDK Runtime Migration Plan

Last Updated: 2026-03-11

## Current Status (2026-03-11)

- Host runtime execution has been cut over to the bot-container Copilot SDK bridge.
- Runtime session lifecycle is now explicit at the CLI level (`runtime status`, `runtime session status|reset|new`, persisted-session-aware `runtime turn`).
- Streaming behavior is normalized behind a shared runtime executor used by both message orchestration and scheduled tasks.
- Black-box CLI regression coverage exists for runtime status/session commands, and an opt-in live runtime harness exists for credentialed validation.
- Functional smoke validation now passes against published artifacts after fixing executable-name resolution and pinning `NETBOT_DATA_DIR` in subprocess workflows.
- Live runtime session persistence validation now passes with a real GitHub token after fixing guard-off mount policy handling, persisted session mount targeting, and writable non-main-group bind mounts.
- The canonical in-container bridge now runs through the .NET bot-runtime entrypoint (`/agent-runtime/netbot-bot-runtime`) with an adapter registry and bridge `describe` surface.
- `CopilotSdkEngineAdapter` now owns bridge-side capability reporting and session metadata persistence (`bridge-session.json`) for per-group session inspection.
- Per-group runtime overrides are explicit via `groups runtime show|set`, including engine, model, and bot-runtime image selection without changing orchestrator concepts.

## Goal

Replace netbot's current agent-execution implementation with a **Copilot SDK-based runtime** while preserving netbot's product model:

- single orchestrator process
- SQLite-backed state and scheduling
- per-group queueing and isolation
- containerized agent execution boundary
- IPC-driven multi-agent coordination
- workspace-file-driven personality and context
- channel-first message routing

This is a **tool/runtime change, not a product-concept change**.

netbot remains:

- a chat-native orchestrator
- a scheduler
- an IPC router
- a persistence layer
- an isolation boundary manager

The runtime engine becomes swappable.

---

## Strategic Direction

### Primary runtime target

- **Copilot SDK** becomes the first-class engine implementation.

### Required future flexibility

The new design must allow later support for:

- Claude CLI
- direct provider adapters
- other CLI- or SDK-based runtimes
- mixed-mode deployments where different groups, agents, or task types use different engines

### Architectural rule

Engine choice must not leak into the orchestrator, scheduler, queue, storage, or channel layers.

Only the runtime boundary and engine adapter layer should know whether a turn is executed by:

- Copilot SDK
- Claude CLI
- a future SDK
- a future composite router

---

## Core Objectives

1. **Keep the product shape stable**
   netbot must keep its current message, task, IPC, queue, storage, and channel concepts.

2. **Make tool execution truthful**
   The runtime must only claim tools it can actually execute inside the isolated environment.

3. **Keep container isolation as the trust boundary**
   We are not moving execution back into the host. The host orchestrates; the container executes.

4. **Unify runtime behavior**
   We should end with one clear runtime story, not multiple overlapping execution paths with different capability truths.

5. **Make engine choice pluggable**
   Copilot SDK is first, but the design must make future runtime adapters straightforward.

6. **Reduce custom agent-loop code**
   We should stop maintaining bespoke planning/tool-loop logic that mature runtimes already provide.

7. **Keep netbot in charge of policy**
   Permissions, routing, sessions, scheduling, identity, and delivery remain netbot responsibilities.

---

## Current Problems To Solve

## 1. Runtime model is split and transitional

Today we have multiple overlapping paths:

- legacy Agent Framework host path
- bot-container proxy path via `AF_RUN_URL`
- custom direct in-container OpenAI runtime path

This creates complexity in:

- capability truth
- debugging
- env var contracts
- testing
- long-term maintenance

## 2. Tool truth has been patched rather than designed

`RuntimeCapabilityPromptBuilder` currently compensates for runtime mismatch by changing what the prompt claims. That was the right short-term safety fix, but it is not the target architecture.

The target is:

- runtime capabilities come from the runtime implementation itself
- prompt truth follows runtime truth automatically

## 3. The current direct runtime is still custom infrastructure

The Phase B in-container runtime solved an honesty problem, but it still leaves netbot owning:

- completion orchestration
- tool-call loop logic
- provider wiring
- session persistence behavior
- tool schemas and execution glue

That is too much engine-specific responsibility for netbot long-term.

## 4. Engine choice is currently hard-coded into the implementation

Environment variables and code paths currently assume:

- Agent Framework, or
- custom OpenAI-based direct runtime

That does not scale to:

- Copilot SDK first
- Claude CLI later
- per-group runtime selection
- future runtime combinations

## 5. Cleanup debt is accumulating

If we add Copilot SDK without removing obsolete paths, we will keep paying for:

- duplicate tests
- duplicate env contracts
- duplicated docs
- operator confusion
- hidden fallback behavior

---

## Target Architecture

## Layer 1: netbot host stays stable

These areas should remain conceptually unchanged:

- `MessageOrchestrator`
- `TaskSchedulerRunner`
- `GroupQueue`
- SQLite store
- IPC watcher/processor
- channel adapters / channel skills
- workspace context loading
- sub-agent lifecycle via IPC

These layers should continue to speak only in netbot concepts:

- `AgentRunRequest`
- `AgentRunResult`
- `AgentStreamEvent`
- group folders
- chat JIDs
- scheduled tasks
- session IDs

## Layer 2: runtime boundary becomes engine-neutral

Keep `IAgentRuntime` as the host-facing contract unless there is a compelling reason to expand it.

Add an engine-neutral internal model behind it:

- `RuntimeEngineKind` — e.g. `copilot-sdk`, `claude-cli`, `custom-provider`
- `RuntimeEngineConfig` — engine-specific config envelope
- `IRuntimeEngineAdapter` — engine-specific implementation boundary
- `IRuntimeSelectionPolicy` — chooses engine for a turn, group, or task

The host should ask for a runtime turn, not for “Copilot” specifically.

## Layer 3: container runtime bridge becomes canonical

The host-side runtime path should converge on one clear execution contract:

1. host builds canonical `AgentRunRequest`
2. host launches isolated bot container for the turn
3. container runtime bridge executes the selected engine
4. bridge emits structured `AgentRunResult` / `AgentStreamEvent`
5. host persists state and delivers outbound results

The container bridge is where engine-specific code belongs.

## Layer 4: Copilot SDK adapter is first implementation

The first production adapter should:

- create or resume per-group sessions
- set working directory to the mounted group workspace
- expose only allowed tools
- wire permission requests into netbot policy
- expose streaming events back to host
- support skill directories and future MCP wiring where appropriate
- report structured tool lifecycle events

## Layer 5: future engine adapters follow the same model

Later adapters should match the same bridge contract:

- `ClaudeCliEngineAdapter`
- `CompositeEngineAdapter`
- `DirectProviderEngineAdapter`

This allows:

- per-group engine choice
- per-task engine choice
- policy-based selection later

without changing orchestrator logic.

---

## Runtime Design Principles

1. **Container-first execution**
   The engine runs inside the bot container, not on the host.

2. **Stable outer contract**
   `AgentRunRequest` / `AgentRunResult` remain the durable interface between host and runtime bridge.

3. **Engine-specific code stays behind adapters**
   No Copilot SDK logic in queue, scheduler, store, or channels.

4. **Runtime reports capabilities**
   Stop inferring capability truth from environment heuristics where possible.

5. **Policy is controlled by netbot**
   The runtime may request actions; netbot decides what is allowed.

6. **Streaming is a first-class behavior**
   Do not treat streaming as optional polish. It is part of the runtime contract.

7. **Session ownership is explicit**
   Decide clearly which layer owns session IDs, session resumption, reset, and compaction.

---

## Implementation Plan

## Phase 0 - Freeze the target and stop adding runtime debt

### Objective

Prevent more divergence while migration work is underway.

### Actions

- Declare Copilot SDK migration as the target runtime direction.
- Freeze new feature work that depends on Agent Framework-specific runtime behavior.
- Freeze expansion of the custom direct OpenAI runtime except for critical bug fixes.
- Treat `AgentRunRequest` / `AgentRunResult` / `AgentStreamEvent` as the stable external runtime contract.

### Deliverables

- This plan document
- runtime-migration decision recorded in docs

### Exit criteria

- team uses this plan as the runtime source of truth
- no new AF-specific product features are added

---

## Phase 1 - Introduce an engine-neutral runtime abstraction beneath the host

### Objective

Create a runtime architecture that supports Copilot SDK now and other engines later.

### Actions

- Keep `IAgentRuntime` as the host-facing abstraction.
- Add engine-neutral runtime models and selection types.
- Introduce `IRuntimeEngineAdapter` or equivalent internal abstraction.
- Add explicit engine identity to runtime configuration and status surfaces.
- Add a runtime selection policy with a simple default:
  - all groups use Copilot SDK initially

### Design constraints

- do not change orchestrator concepts
- do not make queue/scheduler/channel code runtime-specific
- avoid speculative complexity beyond one level of engine abstraction

### Deliverables

- engine-neutral runtime abstraction design
- host runtime selection policy
- config model for choosing engine per group later

### Exit criteria

- host runtime can select an engine implementation without changing orchestrator code

---

## Phase 2 - Replace the current bot runtime path with a canonical runtime bridge

### Objective

Make one runtime bridge the only supported bot-container execution mechanism.

### Actions

- Redesign the bot container entrypoint around a runtime bridge, not around AF proxy fallback.
- Decide on one of these implementation shapes:
  - a .NET bridge executable inside the bot container using Copilot SDK directly
  - a thin bridge process that connects to a local headless Copilot CLI server
- Keep stdin/stdout request/result behavior so the host contract stays stable.
- Make streaming events available through a structured channel, not only final stdout.

### Cleanup targets

- retire `AF_RUN_URL` as a primary runtime dependency
- stop treating proxy mode and direct mode as equal long-term execution paths
- remove runtime-mode heuristics from the host when the bridge becomes canonical

### Deliverables

- canonical bot runtime bridge
- clear runtime startup contract
- structured error handling and health reporting

### Exit criteria

- the host has one clear container execution story
- the runtime bridge can execute a full turn without host-side tool-loop logic

---

## Phase 3 - Implement `CopilotSdkEngineAdapter`

### Objective

Use Copilot SDK as the real agent runtime inside the container.

### Responsibilities of the adapter

- create/resume Copilot sessions
- configure model and reasoning settings
- set working directory to the group workspace mount
- configure allowed/excluded tools
- wire custom netbot-owned tools if needed
- handle permission requests using netbot policy
- surface streaming deltas and tool events
- emit normalized final result

### Required behaviors

- truthful tool exposure
- per-group session continuity
- reset/new-session behavior
- deterministic error mapping
- structured usage and lifecycle telemetry

### Recommended implementation choices

- prefer the .NET Copilot SDK inside the bridge so netbot stays in one main implementation language on the host/runtime boundary
- keep any Node-only helper scripts limited to container utility tasks if still needed
- avoid parsing CLI text output; use SDK/session events wherever possible

### Deliverables

- `CopilotSdkEngineAdapter`
- per-group session persistence strategy
- tool/permission event normalization
- runtime health probe

### Exit criteria

- end-to-end message execution works through Copilot SDK in the container
- tool execution is real and observable
- prompt capability truth is driven by actual runtime configuration

---

## Phase 4 - Move permissions and tool truth into the runtime policy layer

### Objective

Replace prompt-based safety compensation with runtime-backed capability control.

### Actions

- Define runtime capability descriptors returned by the selected engine adapter.
- Update prompt building to consume adapter-reported capabilities rather than environment inference.
- Unify permission handling for:
  - SDK built-in tools
  - netbot-owned custom tools
  - future engine adapters
- Define tool policy tiers:
  - always allowed
  - always denied
  - requires approval
- Route approval requests through a stable netbot interface so future channels and UIs can respond consistently.

### Deliverables

- runtime capability descriptor model
- unified permission guard pipeline
- removal or major simplification of `RuntimeCapabilityPromptBuilder`

### Exit criteria

- netbot no longer needs heuristic capability prompt modes to stay honest

---

## Phase 5 - Cleanup and remove obsolete runtime code

### Objective

Pay down migration debt instead of carrying both worlds indefinitely.

### Removal candidates

- `src/netbot.Runtime.AgentFramework/`
- Agent Framework-specific runtime env vars and docs where no longer needed
- `functional/runtime-service-openai/` if no longer part of production direction
- `containers/bot/agent-runtime/` custom direct runtime if superseded by Copilot SDK bridge
- proxy/direct mode split in `containers/bot/agent-runner/index.mjs`
- AF-specific diagnostics in `doctor` and setup flows

### Refactor targets

- simplify `ContainerIsolationRuntime` so it becomes a container launcher and result adapter, not a multi-mode runtime switchboard
- simplify runtime config resolution so it describes engine choice rather than legacy transport details
- update docs, deploy scripts, and compose templates to reflect the new runtime

### Deliverables

- obsolete runtime paths removed
- env var surface reduced and documented
- tests updated to the new single-path runtime model

### Exit criteria

- there is one supported primary runtime path in production
- dead runtime branches are removed, not merely deprecated in comments

---

## Phase 6 - Add engine selection without changing core concepts

### Objective

Prepare for future runtime diversity without prematurely complicating the current delivery.

### Initial behavior

- system default engine: `copilot-sdk`
- per-group override support in config/store design, even if CLI management lands later

### Future-ready behaviors

- task-type-based engine selection
- per-agent engine selection
- fallback engine chain
- policy-based mixed runtime routing

### Important rule

Do **not** implement ad hoc engine switching in orchestrator code.

All selection belongs in:

- runtime selection policy
- config/store
- engine adapter layer

### Deliverables

- engine selection data model
- engine registry
- reserved config surface for future adapters

### Exit criteria

- adding a second engine later does not require redesigning the host runtime boundary

---

## Required Restructuring

## Host-side runtime structure after migration

Recommended steady-state host structure:

- `IAgentRuntime` — host-facing runtime contract
- `ContainerIsolationRuntime` — isolated execution boundary only
- `RuntimeSelectionPolicy` — chooses engine kind/config
- `RuntimeCapabilityService` — describes actual capabilities
- `RuntimeHealthService` — health/readiness/doctor integration

## Container-side runtime structure after migration

Recommended steady-state bot container structure:

- runtime bridge entrypoint
- `CopilotSdkEngineAdapter`
- engine session manager
- permission adapter
- event normalizer
- netbot IPC helper tools as explicit custom tools or sidecar utilities

## Configuration restructuring

Move from transport-specific env conventions toward engine-oriented configuration.

Example target concepts:

- `NETBOT_RUNTIME_ENGINE=copilot-sdk`
- `NETBOT_RUNTIME_ENGINE_MODE=headless|embedded`
- `NETBOT_RUNTIME_DEFAULT_MODEL=...`
- provider credentials or engine-specific auth grouped under engine config

Avoid future config names that hard-code implementation details like:

- AF URL
- direct runtime mode
- provider-specific assumptions at the host layer

---

## Missing Functionality Still Required

The runtime migration does **not** complete netbot by itself. The following work remains necessary to meet core objectives.

## Priority A - must land as part of the runtime migration

1. **True streaming delivery across all execution paths**
   `MessageOrchestrator` has partial streaming use; `TaskSchedulerRunner` still needs equivalent behavior.

2. **Runtime health and doctor coverage**
   `doctor`, `setup`, and `status` must understand the new runtime engine and report meaningful readiness failures.

3. **Session lifecycle controls**
   We still need clear support for:
   - resume
   - reset
   - fresh session creation
   - future compaction hooks

4. **Permission and approval integration**
   SDK built-in permissions, custom tool permissions, and future web/chat approval surfaces need one unified path.

5. **Per-group model/runtime configuration**
   Group-level runtime settings must become explicit if we want engine flexibility later.

6. **Runtime event normalization**
   Tool start/progress/complete, streaming deltas, session idle, and error events must be mapped into netbot-native events.

## Priority B - directly adjacent to core goals

1. **Conversation compaction**
   Long-lived group sessions need a deliberate compaction strategy.

2. **Inline model / reasoning directives**
   `:model`, `:think`, `/models`, and related controls remain missing.

3. **Per-group send policy and rate shaping**
   Outbound flooding and partial-markdown behavior still need policy controls.

4. **Doctor depth improvements**
   Orphaned session detection, runtime drift detection, and workspace validation remain incomplete.

5. **Attachment/media ingress**
   Voice, images, links, and file staging are still missing and matter for a real chat-native agent.

## Priority C - important, but not blockers for the runtime swap

1. approved-sender elevated mode
2. mention gating and reactions
3. richer model catalog management
4. config file and live config reload
5. semantic memory and hybrid retrieval
6. gateway/web control plane
7. full agent CRUD and bindings

---

## Detailed Work Breakdown

## Workstream 1 - Architecture and contracts

- define engine-neutral runtime adapter contracts
- define runtime capability model
- define runtime selection model
- define runtime health model
- define normalized event model

## Workstream 2 - Copilot SDK bridge

- implement Copilot SDK container bridge
- implement session create/resume/reset
- implement streaming and tool event forwarding
- implement permission request mapping
- implement capability reporting

## Workstream 3 - Host integration

- refactor `ContainerIsolationRuntime`
- remove AF assumptions from `Program.cs` wiring and doctor/setup/status
- wire scheduler streaming
- wire runtime health and status surfaces

## Workstream 4 - Cleanup

- remove obsolete runtimes and env vars
- delete dead docs and scripts
- simplify tests to one primary runtime path
- update deploy assets and compose templates

## Workstream 5 - Future engine readiness

- add engine registry
- add per-group runtime config storage design
- add placeholder `ClaudeCliEngineAdapter` design notes without implementing it yet

---

## Acceptance Criteria

The migration is complete when all of the following are true:

1. A standard message turn runs through Copilot SDK inside the bot container.
2. A scheduled task runs through the same runtime path.
3. Tool execution is truthful, observable, and policy-controlled.
4. The orchestrator, queue, scheduler, storage, and channel layers remain engine-agnostic.
5. The host runtime path no longer depends on Agent Framework or the custom direct OpenAI loop.
6. Runtime capabilities are reported by the adapter, not guessed from prompt heuristics.
7. `doctor` and `status` can explain which engine is active and whether it is healthy.
8. The design leaves room for future adapters such as Claude CLI without another architecture rewrite.

---

## Suggested Execution Order

### Stage 1 - Architecture first

1. finalize engine-neutral runtime boundary
2. define config and capability model
3. define cleanup scope up front

### Stage 2 - Get Copilot SDK working end-to-end

1. implement container runtime bridge
2. implement `CopilotSdkEngineAdapter`
3. prove end-to-end message turn
4. prove scheduled task turn

### Stage 3 - Replace, then remove

1. switch host runtime to new bridge
2. update doctor/status/setup
3. remove AF and custom direct-runtime branches

### Stage 4 - Harden the new runtime

1. unify permissions and approvals
2. complete streaming normalization
3. add session reset/new behavior
4. add missing runtime observability

### Stage 5 - Prepare for multi-engine future

1. add engine registry and per-group selection design
2. document future `ClaudeCliEngineAdapter`
3. avoid implementing a second engine until the first migration is stable

---

## Scope Guardrails

To keep this migration on target, we should **not** do the following during the core swap unless required by the new runtime path:

- redesign channel architecture
- redesign IPC protocol semantics
- redesign storage schema unrelated to runtime choice
- build full semantic memory first
- build gateway/API server first
- add broad new product features that depend on the runtime

The runtime migration should reduce complexity, not become a vehicle for product sprawl.

---

## Final Position

The right end state is:

- netbot remains the orchestrator
- the bot container remains the execution boundary
- Copilot SDK becomes the first real engine adapter
- engine choice becomes pluggable
- current transitional runtime code is removed after replacement

This keeps the concept stable while changing the toolchain underneath it.