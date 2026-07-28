# netbot Agentic Engine Reference Architecture (.NET 10)

Last Updated: 2026-02-17

> Historical note: this document captures the engine-layer architecture and remains useful design context, but the current operator and product source of truth lives in `README.md`, `docs/local-development.md`, `docs/control-plane-architecture.md`, and `docs/documentation-maintenance.md`.

## Objective

Build a self-contained agentic engine in `netbot` that:

- runs natively under .NET 10,
- can be used as a standalone CLI host,
- can be embedded as a library/SDK in other .NET applications,
- removes dependency on Claude Code-specific runtime loops,
- supports skill execution in three script ecosystems under .NET orchestration:
  - .NET (C#)
  - Python
  - TypeScript

---

## Product Shape

Use one core engine with two delivery surfaces:

1. **CLI Host** (`netbot.App`)
   - Operator UX (`run`, `status`, `doctor`, `groups`, `tasks`, `send`, `schedule`).
   - Local process host for orchestration and lifecycle.

2. **Embeddable Engine API** (`netbot.Core` contracts + `netbot.Infrastructure` implementation)
   - Referenced by external apps as a library.
   - Exposes a stable run/stream API for agent turns and skill execution.

This enables netbot to be both an application and an engine platform.

---

## Layered Architecture

### 1) `netbot.Core` (contracts + policies)

- Runtime contracts (`IAgentRuntime`) and request/response records.
- Engine contracts (`IAgenticEngine`) for run + stream semantics.
- Skill contracts:
  - `ISkillExecutionEngine`
  - `ISkillScriptRuntime`
  - `SkillExecutionRequest` / `SkillExecutionResult`
  - runtime kind enum (`DotNet`, `Python`, `TypeScript`)
- No process execution implementation details.

### 2) `netbot.Infrastructure` (implementations)

- `AgenticEngine` implementation (composes `IAgentRuntime`).
- Script runtime adapters:
  - `DotNetSkillScriptRuntime`
  - `PythonSkillScriptRuntime`
  - `TypeScriptSkillScriptRuntime`
- `SkillExecutionEngine` runtime dispatcher.
- Storage, queue, scheduling, IPC, and container execution.

### 3) Bot-container runtime bridge (agent execution backend)

- Concrete `IAgentRuntime` path is the bot-container bridge hosted by `netbot.App` and `containers/bot/agent-runtime`.
- Supports Copilot-backed execution plus BYOK provider execution inside the bot container.

### 4) `netbot.App` (composition root)

- CLI command surface.
- Wires engine + runtime + channel + scheduler + persistence.
- Owns operator lifecycle and cancellation.

---

## Execution Flow

### A) Inbound Message Turn

1. Channel receives inbound message.
2. Message orchestrator persists and enqueues by group.
3. Engine receives an `AgentEngineRequest`.
4. Engine delegates to `IAgentRuntime` through the bot-container bridge.
5. Stream or final result is routed outbound.
6. Session updates are persisted.

### B) Skill Invocation Turn

1. Agent/tool policy resolves a skill script descriptor.
2. `ISkillExecutionEngine` selects runtime by `ScriptRuntimeKind`.
3. Runtime executes the script process with timeout + captured output.
4. Result normalized into `SkillExecutionResult` and returned to engine/agent.

---

## Skill Runtime Model

### Runtime Kinds

- `DotNet`: executes C# skill scripts/projects under `dotnet`.
- `Python`: executes skill scripts under `python`.
- `TypeScript`: executes skill scripts under `npx tsx` (or equivalent command override).

### Runtime Contracts

- Runtime must receive a normalized `SkillExecutionRequest`.
- Runtime must return deterministic `SkillExecutionResult` including:
  - `Succeeded`
  - `Output`
  - `Error`
  - `ExitCode`
  - `TimedOut`
  - `Duration`
- Runtime execution must remain host-controlled by .NET (no direct autonomous shelling by model output).

### Process Safety Controls

- bounded timeout per skill run,
- explicit working directory,
- explicit env var merge model,
- structured error return (no swallowed failures),
- optional future allowlist for executable/entrypoint constraints.

---

## Embedding Pattern

External app integration pattern:

1. Reference `netbot.Core` + `netbot.Infrastructure`.
2. Construct `IAgentRuntime` using the same runtime bridge contract used by `netbot.App`.
3. Construct `ISkillExecutionEngine` with desired runtimes.
4. Construct `IAgenticEngine`.
5. Call `RunTurnAsync` / `StreamTurnAsync` from host app.

This preserves host ownership and makes netbot engine reusable in services, desktop apps, or worker processes.

---

## Reference Interfaces (implemented in this phase)

- `IAgenticEngine` in `netbot.Core.Hosting`
- `ISkillExecutionEngine` in `netbot.Core.Skills`
- `ISkillScriptRuntime` in `netbot.Core.Skills`
- Runtime implementations in `netbot.Infrastructure.Skills`

This creates the stable seam for future incremental migration of orchestration internals without API churn.

---

## Migration Plan

### Phase A (now)

- Add architecture + contracts + script runtime scaffolding.
- Keep existing run loop intact.

### Phase B

- Route scheduler/IPC-triggered skill executions through `ISkillExecutionEngine`.
- Add skill registry and manifest schema.

### Phase C

- Promote `IAgenticEngine` as primary orchestration entrypoint for CLI and embedding.
- Keep `netbot.App` as host-only shell.

### Phase D

- Add policy hardening and provenance/audit logs for skill runs.
- Add deterministic integration tests across all three script runtimes.

---

## Acceptance Criteria for Architecture Baseline

1. Engine contracts exist and compile under .NET 10.
2. Script runtime dispatch supports .NET, Python, TypeScript kinds.
3. CLI host can remain functional while adopting the engine incrementally.
4. No Claude Code runtime dependency is required for core engine contracts.
