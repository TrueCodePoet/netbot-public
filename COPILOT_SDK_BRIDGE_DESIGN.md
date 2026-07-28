# netbot Copilot SDK Bridge Design

Last Updated: 2026-03-11

## Purpose

Define the concrete runtime bridge shape for running Copilot SDK inside the bot container while keeping netbot's host-side architecture unchanged.

This document is the implementation target for Phase 2 and Phase 3 of `COPILOT_SDK_RUNTIME_MIGRATION_PLAN.md`.

---

## Non-Goals

- redesign netbot's queue, scheduler, IPC, or storage model
- move execution back to the host
- change group/chat/task concepts
- commit to Copilot SDK as the only future engine

---

## Core Design Rule

The host speaks only in netbot runtime envelopes.

The container bridge translates those envelopes into engine-specific session and tool behavior.

Host contract stays:

- `AgentRunRequest`
- `AgentRunResult`
- `AgentStreamEvent`

---

## High-Level Architecture

```text
netbot host
  MessageOrchestrator / TaskSchedulerRunner
    -> IAgentRuntime
      -> ContainerIsolationRuntime
        -> bot container stdin/stdout contract

bot container
  runtime bridge
    -> engine adapter registry
      -> CopilotSdkEngineAdapter
        -> Copilot SDK
          -> Copilot CLI headless runtime
```

---

## Execution Model

## Host side

1. Build canonical `AgentRunRequest`
2. Resolve engine decision via `IRuntimeSelectionPolicy`
3. Launch bot container with:
   - mounted group workspace
   - mounted runtime session directory
   - mounted IPC tasks path
   - engine env/config
4. Send request JSON over stdin
5. Receive streamed events and final result
6. Persist session/result state and deliver outbound messages

## Container side

1. Read `AgentRunRequest` from stdin
2. Resolve engine adapter from `NETBOT_RUNTIME_ENGINE`
3. Load or resume engine session for `GroupFolder`
4. Execute turn using engine-specific runtime
5. Emit normalized stream events
6. Emit final `AgentRunResult`

---

## Bot Container Components

Recommended components inside the bridge:

- `RuntimeBridgeProgram`
  - entrypoint
  - request parsing
  - adapter selection
  - final result emission

- `IContainerRuntimeEngineAdapter`
  - `RunTurnAsync(...)`
  - `StreamTurnAsync(...)`
  - `DescribeCapabilities()`
  - `HealthCheckAsync()`

- `CopilotSdkEngineAdapter`
  - Copilot-specific implementation

- `BridgeSessionStore`
  - maps group folder to engine session ID / metadata

- `BridgePermissionAdapter`
  - converts engine permission requests into netbot approval/policy decisions

- `BridgeEventNormalizer`
  - converts engine-native events into `AgentStreamEvent`

---

## Recommended Copilot SDK Shape

## Adapter mode

Use Copilot SDK programmatically, not CLI text scraping.

Recommended structure:

1. runtime bridge process starts
2. creates a Copilot SDK client or connects to local headless CLI server
3. creates or resumes a session for the group
4. configures:
   - working directory
   - model
   - allowed/excluded tools
   - skills directories
   - permission handler
   - streaming enabled
5. sends the user prompt
6. listens for:
   - assistant deltas
   - tool start/progress/complete
   - permission requests
   - session idle / error
7. returns normalized final result

## Preferred implementation choice

Prefer a .NET bridge implementation if feasible so the host/runtime boundary stays in one primary language family.

If that proves impractical, a small Node bridge is acceptable as long as:

- the host contract stays stable
- engine-specific code does not leak into the host
- event normalization stays structured

---

## Session Model

Each group folder should map to one runtime session identity.

Recommended metadata persisted in the mounted runtime session directory:

- group folder
- engine kind
- engine session ID
- current model
- created at
- last used at
- reset generation or revision

Required behaviors:

- resume existing session on normal follow-up turns
- create new session when no session exists
- explicit reset should discard previous session identity
- engine mismatch should create a fresh session rather than trying to reuse incompatible state

---

## Permission Model

Permissions must remain netbot-controlled even when the engine offers built-in tools.

Recommended flow:

1. Copilot SDK requests permission for tool/action
2. adapter maps request into netbot permission categories
3. netbot policy decides:
   - allow
   - deny
   - require approval
4. if approval is required, bridge blocks until response or timeout
5. adapter returns decision to engine

Required categories at minimum:

- read
- write
- shell
- url/web
- mcp/custom tool

---

## Tool Strategy

We should divide tools into three classes.

## 1. Engine-native tools

Examples:

- file reads/writes
- grep/search
- shell/bash
- web fetch

Use these when the engine/runtime supports them correctly inside the container.

## 2. netbot-owned custom tools

Examples:

- spawn/report-result IPC helpers
- channel-aware delivery helpers if ever needed
- scheduler/task management helpers
- other netbot-specific orchestration functions

These should be exposed explicitly through the adapter, not implied through prompts.

## 3. Future composite tools

Examples:

- semantic memory retrieval
- higher-level multi-agent operations
- admin/diagnostic tools

These can be layered later without changing the bridge contract.

---

## Streaming Contract

The bridge must normalize streaming into netbot-native events.

Recommended event categories:

- `message_delta`
- `message_complete`
- `reasoning_delta` if supported
- `tool_start`
- `tool_progress`
- `tool_complete`
- `permission_requested`
- `session_idle`
- `error`

The host can then decide how to translate those into:

- typing indicators
- partial sends
- final chat messages
- structured scheduler logs

---

## Host/Bridge Contract

## stdin

Input remains serialized `AgentRunRequest` JSON.

Potential future extension:

- include `RuntimeMetadata` envelope if additional runtime-selection data is needed without changing the core request model

## stdout

Final stdout should remain a serialized `AgentRunResult` JSON record.

## streaming side channel

Preferred options, in order:

1. emit structured NDJSON events on stdout followed by a final sentinel result envelope
2. emit streaming events on stderr and final result on stdout
3. keep final-result-only behavior temporarily, but only as a migration step

Recommendation:

- adopt NDJSON event envelopes so the host can parse both stream events and the final result from one process channel cleanly

---

## Environment Contract

Recommended stable envs:

- `NETBOT_RUNTIME_ENGINE`
- `NETBOT_RUNTIME_BRIDGE_MODE`
- `NETBOT_GROUP_FOLDER`
- `NETBOT_RUNTIME_SESSION_DIR`
- `NETBOT_DATA_DIR`
- `NETBOT_SKILLS_DIR`
- engine auth/provider envs as needed

Compatibility envs like `NETBOT_BOT_RUNTIME_MODE` should remain temporary and be removed once the bridge is canonical.

---

## Health Checks

The bridge should support a lightweight readiness check that verifies:

- engine is configured
- auth is present
- session directory is writable
- working directory exists
- CLI/server dependency is reachable if used

This should feed back into host `doctor` output.

---

## Failure Handling

Bridge failures should normalize into deterministic error categories such as:

- `engine_not_configured`
- `auth_missing`
- `session_resume_failed`
- `permission_timeout`
- `tool_execution_failed`
- `engine_process_failed`
- `stream_parse_failed`

Avoid returning free-form only errors when a stable category exists.

---

## Future Adapter Compatibility

The bridge design should work for future engines by keeping these stable:

- request envelope
- result envelope
- normalized event model
- permission adapter interface
- session metadata store

This allows future adapters like `ClaudeCliEngineAdapter` to plug into the same bridge with minimal host changes.

---

## Immediate Implementation Sequence

1. finalize bridge process contract
2. choose .NET vs Node implementation for the first Copilot SDK bridge
3. implement `CopilotSdkEngineAdapter`
4. implement session persistence for group sessions
5. implement permission and tool event normalization
6. wire host parsing for structured stream events
7. switch host runtime to the new bridge
8. remove legacy runtime branches

---

## Success Criteria

This bridge design is considered successfully implemented when:

1. a normal message turn runs through Copilot SDK in the bot container
2. a scheduled task uses the same bridge path
3. streaming and tool events are visible to the host
4. permissions are enforced through netbot policy
5. per-group session continuity works
6. the host no longer depends on AF proxy or custom direct OpenAI loop as primary paths