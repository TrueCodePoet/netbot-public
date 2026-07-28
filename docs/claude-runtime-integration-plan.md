# Claude Runtime Integration Plan

Last Updated: 2026-03-16

## Implementation Status

Implemented in this branch:

- `claude-cli` now resolves to a real Claude Agent SDK adapter in `containers/bot/agent-runtime/Program.cs`.
- the bot image installs a dedicated Claude helper from `containers/bot/agent-runtime/js/`.
- Claude turns execute through a Node helper that uses Anthropic's Agent SDK and exposes netbot agent tools through an in-process MCP server.
- runtime capability and status surfaces now treat Claude as a supported direct-tool runtime.
- integration coverage exists for Claude runtime status, container wiring, and bridge registration.
- a new `JarvisAgent` workspace and the checked-in local server plane (`server-plane.local.json`) provide Claude-backed persona validation alongside the Copilot-backed Steve agent.

Current known gaps after implementation:

- the canonical stored engine name is still `claude-cli`; the `claude-sdk` rename or alias migration has not been done.
- `RuntimeBridgeContext.ConfigDirectory` is still implicitly named `copilot-config` and has not yet been generalized.
- Claude event normalization currently emits `text`, `reasoning`, `tool_start`, and `result`; richer `tool_progress` and `tool_result` parity is still pending.
- enterprise auth modes are recognized in readiness checks, but only the `ANTHROPIC_API_KEY` path is implemented end to end.
- the full integration suite still has one unrelated session-id assertion failure outside the Claude and Jarvis changes.

## Goal

Add a fully featured Claude-backed agent runtime to netbot while preserving the existing per-agent runtime-selection model.

This plan assumes Claude support is implemented with Anthropic's Agent SDK, not by trying to re-create Claude's tool/session behavior directly inside the .NET host.

## Parity Position

Copilot and Claude should be treated as peer runtimes.

The target architecture is runtime parity, not runtime preference.

That means:

- the host and control plane should remain engine-neutral,
- either engine should be selectable per agent or per group,
- status, session persistence, tool policy, and permission enforcement should work the same way for both engines,
- no operator workflow should assume Copilot is the "real" runtime and Claude is a secondary path.

The only acceptable short-term imbalance is implementation maturity during rollout. If Copilot is ahead temporarily because it already exists, that is a migration fact, not the intended product model.

## Verified Current State

The current codebase already has most of the selection and isolation plumbing needed for multi-runtime support:

- `ContainerExecutionConfig` already supports a runtime engine, model, reasoning effort, permissions, tool policy, and channel policy.
- `ContainerExecutionConfigResolver` already applies per-group `ContainerConfigJson` overrides.
- `DeterministicRuntimeSelectionPolicy` already recognizes `claude-cli` as an explicit engine value.
- `ContainerIsolationRuntime` already passes `NETBOT_RUNTIME_ENGINE` into the bot-runtime container.
- sub-agent spawning already pins the current runtime engine and model into `ContainerConfigJson` so child agents can inherit the parent runtime choice.

The bridge implementation now exists, but parity cleanup is still incomplete.

Today, `containers/bot/agent-runtime/Program.cs` routes:

- `copilot-sdk` to a real adapter, and
- `claude-cli` to a real Claude Agent SDK-backed adapter.

That means Claude is now a working runtime, not just a configuration token.

## Main Design Decision

Implement Claude support as a dedicated Agent SDK bridge inside the bot-runtime container, with the .NET bridge remaining the stable engine-neutral entry point.

Do not try to port the Agent SDK into C#.

Recommended shape:

1. Keep `netbot-bot-runtime` as the single executable launched by `ContainerIsolationRuntime`.
2. Add a real Claude adapter behind the existing bridge contract.
3. Let that adapter invoke a Node-based helper that uses Anthropic's Agent SDK.
4. Normalize Claude SDK events into the existing bridge protocol so the rest of netbot stays runtime-neutral.

This is the lowest-risk approach because the bot container already includes Node 22, and Anthropic's Agent SDK is a TypeScript/Python integration surface rather than a .NET one.

## Why A Node Helper Is The Right Boundary

The current bot image already uses `node:22-bookworm-slim` and installs runtime tooling there. That makes a Node helper the natural implementation boundary for Claude.

Benefits:

- avoids embedding provider-specific protocol logic in the orchestration host,
- keeps the bridge contract stable for other engines,
- lets netbot use the Agent SDK as designed, including sessions, tools, hooks, and MCP,
- reduces the amount of duplicated session-management logic in C#,
- makes future provider runtimes easier to add with the same pattern.

## Proposed Runtime Model

### Engine Naming

The code currently uses `claude-cli`, but the target implementation is the Agent SDK.

Recommended approach:

- introduce `claude-sdk` as the canonical engine name,
- keep `claude-cli` as a backward-compatible alias for one migration window,
- normalize both names to the same Claude adapter internally,
- update operator-facing docs and CLI output to prefer `claude-sdk`.

If preserving the existing value is more important than naming clarity, keep the stored engine string as `claude-cli` but explicitly document that it is implemented via the Agent SDK.

### Selection Scope

Per-agent runtime selection should continue to resolve in this order:

1. per-group `ContainerConfigJson.runtime.engine`
2. environment default via `NETBOT_RUNTIME_ENGINE` or `NETBOT_AGENT_RUNTIME_ENGINE`
3. runtime-selection fallback policy

This is already close to the current design and should not be reworked.

### Sub-Agent Inheritance

Sub-agents should inherit the parent engine, model, and runtime permission profile by default.

That behavior is already aligned with the pinned `ContainerConfigJson` logic in `IpcProcessor`. Claude support should preserve it instead of creating a separate sub-agent runtime-selection path.

## Adapter Responsibilities

The Claude adapter should satisfy the same responsibilities as the current Copilot adapter.

### 1. Describe

`describe` should report:

- engine and bridge mode,
- configured model,
- readiness and health errors,
- credential mode and credential status,
- session directory and persisted session metadata,
- direct tools and effective permissions,
- normalized capability flags,
- working directory and skill directories,
- whether the engine is supported.

The important change is that capability reporting must become provider-neutral instead of being implicitly Copilot-shaped.

### 2. Turn Execution

`RunTurnAsync` for Claude should:

- reuse an existing session when a valid runtime session id is provided,
- create a new session when no valid session exists,
- stream normalized text and tool events back through the existing bridge protocol,
- return a final assistant message and the effective session id,
- persist session metadata in the same session store used by the bridge.

### 3. Session Persistence

The current `BridgeSessionStore` is minimal and engine-agnostic enough to reuse, but it should likely grow to include:

- runtime engine,
- provider-specific session id when different from the netbot-visible session id,
- model,
- created/last-used timestamps,
- optional session artifact manifest.

Claude support should not invent a second parallel session store format unless the SDK makes that unavoidable.

## Capability Mapping

Claude support should be modeled as a normalized netbot capability surface, not a provider-specific one.

Recommended normalized bridge events:

- `text`
- `reasoning`
- `tool_start`
- `tool_progress`
- `tool_result`
- `result`
- `error`

The Copilot adapter only emits a smaller subset today. Claude implementation is a good point to expand the normalized event model and then backfill Copilot later so both engines converge on one contract.

## Permissions And Tooling

The Claude adapter should map netbot's runtime permission policy onto the Agent SDK tool surface.

Current netbot policy inputs already exist:

- `AllowRead`
- `AllowWrite`
- `AllowShell`
- `AllowUrl`
- `AllowMcp`
- `AllowCustomTools`
- explicit allowed tool ids
- allowed outbound channel ids

Recommended mapping:

- `AllowRead` gates file-read style tools.
- `AllowWrite` gates file mutation tools.
- `AllowShell` gates bash or process tools.
- `AllowUrl` gates web fetch/search tools.
- `AllowMcp` gates MCP server exposure.
- `AllowCustomTools` gates netbot-specific external tools.

Tool filtering should happen before the SDK session starts, not only after the model requests a tool.

## Skills, Workspace, And Project Context

Claude runtime should use the same mounted workspace inputs that Copilot receives today:

- group folder mounted at `/workspace/groups/{group}`,
- filtered `/agent-tools` mount,
- shared skill directory mount,
- persisted runtime-session directory,
- store mount for read-only context access.

The Claude helper should also receive the existing markdown instruction context already assembled by netbot inside the group workspace.

Do not create a second prompt-assembly system for Claude.

If Claude-specific project config is needed, derive it from netbot's existing mounted workspace and generate it deterministically inside the session directory.

## Authentication And Credential Modes

Claude support needs a stricter credential model than the current generic bridge readiness check.

Recommended Claude credential modes:

- `anthropic-api-key`
- `aws-bedrock`
- `google-vertex`
- `azure-foundry`

At minimum, phase 1 should support `ANTHROPIC_API_KEY` cleanly.

The bridge should report a Claude-specific health error when:

- the engine is `claude-sdk` but no valid Claude auth mode is configured,
- a model is set that is incompatible with the selected Claude auth path,
- the Node helper or SDK package is missing from the image.

## Control Plane And Operator Surfaces

The user requirement to select the runtime per agent is already structurally satisfied, but the operator surfaces need to become explicit and consistent.

Required surfaces:

- `groups runtime show`
- `groups runtime set --engine ...`
- `runtime show` or equivalent status output
- control-plane APIs that expose effective runtime config
- group registration/update flows that persist `ContainerConfigJson.runtime.engine`

Recommended operator behavior:

- allow `groups runtime set --engine claude-sdk`
- allow `groups runtime set --model <claude-model>`
- keep `:model` and `:think` directives runtime-neutral
- do not add an in-chat engine-switch directive yet

Holding engine changes to operator or control-plane surfaces is safer than allowing runtime switching from chat.

## Container Image Changes

The bot image currently installs Copilot CLI tooling but not Claude SDK runtime dependencies.

Expected additions:

- Node package(s) required for the Claude Agent SDK helper,
- a checked-in Node helper entry point under `containers/bot/agent-runtime/` or a sibling helper directory,
- optional provider-specific auth helpers only if required by a supported Claude auth mode.

The .NET bridge should remain the process entry point. The container command does not need to change.

## Recommended Implementation Phases

### Phase 1: Real Claude Adapter

Status: complete

- add a working Claude adapter to `RuntimeEngineAdapterRegistry`
- implement a Node helper that executes a single turn through the Agent SDK
- support `ANTHROPIC_API_KEY`
- support session resume/create
- support normalized `text`, `reasoning`, `tool_start`, and `result` events
- persist session metadata
- update `describe` output and readiness checks

### Phase 2: Tool And Permission Parity

Status: partially complete

- map runtime permission policy to Claude tool exposure
- support filtered custom tools via `/agent-tools`
- support MCP exposure under `AllowMcp`
- normalize more detailed tool progress/result events

### Phase 3: Enterprise Auth Modes

Status: not started beyond readiness-mode detection

- add Bedrock, Vertex, and Azure Foundry auth paths
- validate provider-specific model selection
- expose credential mode in runtime status and control-plane responses

### Phase 4: Runtime-Neutral Bridge Cleanup

Status: not started

- rename Copilot-shaped env/config concepts that are now shared across engines
- reduce `COPILOT_*` assumptions in the bridge context where practical
- converge Copilot and Claude adapters on the same normalized event and capability contract

## Immediate Code Changes To Prioritize

1. Generalize the bridge context so `ConfigDirectory` is not implicitly named `copilot-config` for every engine.
2. Expand Claude event normalization to include `tool_progress` and `tool_result` parity where the SDK provides them.
3. Add resumed-session functional coverage under the Claude engine instead of only wiring and status coverage.
4. Add enterprise auth mode implementations for Bedrock, Vertex, and Azure Foundry.
5. Decide whether to keep `claude-cli` as the long-term engine name or introduce `claude-sdk` with backward-compatible aliasing.

## Non-Goals

These should not block the first Claude integration:

- in-chat engine switching,
- redesigning the orchestrator prompt assembly,
- replacing the current group/runtime override model,
- introducing a separate Claude-only bot image,
- changing the host-side `IAgentRuntime` contract.

## Success Criteria

Claude runtime work should be considered successful when all of the following are true:

- Copilot and Claude are both first-class runtime choices in the same control-plane and bot-container model.
- an operator can set a group's runtime engine to Claude,
- an operator can switch between Copilot and Claude without changing the surrounding orchestration model,
- a direct turn runs successfully through the bot container,
- a resumed session continues across turns,
- sub-agents inherit the same Claude runtime unless explicitly overridden,
- tools and permissions are enforced through the existing netbot policy model,
- runtime status surfaces accurately report Claude readiness and credential state,
- the rest of netbot does not need provider-specific branching outside the runtime bridge layer,
- no hidden product behavior, CLI workflow, or control-plane response prefers Copilot over Claude except where a temporary rollout note explicitly documents an incomplete parity gap.