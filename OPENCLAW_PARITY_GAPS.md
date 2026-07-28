# netbot ↔ OpenClaw Parity Gaps

Generated: 2026-02-19  
Last updated: 2026-03-13 — channel protocol v2 rollout documented and partially implemented: Version 2 core channel contracts, dual-protocol bridge behavior, Discord protocol 2 delivery path, and local app-pool lifecycle scripts/docs added
Source: deep analysis against OpenClaw `src/` tree.

Status legend:
- [ ] Not Started
- [~] In Progress
- [x] Complete
- [!] Blocked / Won't Fix

Items marked **scope boundary** were intentionally excluded from netbot v1 (per `NETBOT_PORT_PLAN.md`).

---

## 1. Channels

> **Architecture decision:** Channels are implemented as **channel skills** — container images driven by a `channel.json` manifest, communicating with the orchestrator via the `data/ipc/channels/<id>/` file bus. No channel code lives in netbot core. See [`docs/channel-skill-architecture.md`](docs/channel-skill-architecture.md).

### Core infrastructure

- [x] **`ChannelServiceManager`** — scans `channels/` for manifests, starts/stops/restarts channel containers as long-running sidecars alongside the run loop
- [x] **`ChannelIpcBridge`** — adapts the IPC file bus into the existing `IChannel` / `IInboundMessageChannel` contracts so `MessageOrchestrator` requires no changes; `JsonNamingPolicy.CamelCase` applied so C#/TS schemas align
- [x] **Inbound IPC watcher extension** — `IpcWatcher` watches `data/ipc/channels/<id>/inbound/` and feeds normalized `NewMessage` records into the message pipeline
- [x] **Outbound IPC writer** — writes `send` / `typing` / `reaction` files to `data/ipc/channels/<id>/outbound/` in response to orchestrator calls
- [x] **Channel IPC protocol v1 spec** — JSON schemas for `message`, `send`, `typing`, `reaction`, and `status` file types documented in `docs/channel-skill-architecture.md`
- [x] **Channel IPC protocol v2 foundation** — `netbot.Core` defines namespaced capability constants plus Version 2 envelopes for live activity, staged outbound assets, reply presentation, typing state, and delivery receipts
- [x] **Dual-protocol channel bridge** — `ChannelIpcBridge` now reads Version 1 and Version 2 inbound messages, writes Version 1 or Version 2 outbound envelopes by manifest `ipcProtocolVersion`, stages outbound assets, and drains receipt files
- [x] **Discord protocol 2 rollout** — `channels/discord-ts` now advertises `ipcProtocolVersion: "2"`, supports namespaced capabilities, replace-in-place live updates, outbound asset publish, delivery receipts, and Version 2 status files
- [x] **Staged asset retention cleanup** — outbound Version 2 asset staging now records pending dispatch markers and removes staged files after delivery receipts arrive or the retention window expires
- [x] **Runtime live/activity callsites** — message orchestration and scheduled runs now translate runtime stream phases into Version 2 live updates and publish new runtime session artifacts as outbound channel assets when the channel supports them
- [x] **Port mapping infrastructure** — `ChannelManifest.Ports` field (`IReadOnlyList<string>`), loaded by `ChannelManifestLoader`, emitted as `-p` flags by `ChannelServiceManager.BuildStartArguments`
- [x] **`netbot channels list / enable / disable / restart / logs`** CLI commands — `list` probes container state via `RefreshStatusesAsync` (no unwanted side-effects); `enable`/`disable`/`restart` target a single channel via `StartAsync(id)`/`StopAsync(id)` instead of operating on all channels
- [x] **`doctor` channel checks** — `RunDoctorAsync` calls `RefreshStatusesAsync`, adds `channelsFound`, `channel.<id>.state`, `channel.<id>.restarts`, `channel.<id>.error` entries to the checks output; exit code 1 if any channel is in `Failed` state

### Channel skill packages (each is a separate container image + manifest)

- [x] **WhatsApp channel skill** (`channels/whatsapp-ts/`) — @whiskeysockets/baileys v6, Node 22 Alpine, QR-code pairing, multi-file auth state persisted to bind-mounted `/ipc/auth`, reconnect loop, `WHATSAPP_TRIGGER_PATTERN` group gating; `SETUP.md` covers QR pairing, session management, and group JID lookup; functional scaffold in `functional/llm-whatsapp-ts/`
- [x] **Telegram channel skill** (`channels/telegram-ts/`) — Telegraf v4, long polling (no port required), @mention + `TRIGGER_PATTERN` gating, Markdown replies chunked at 4000 chars; `SETUP.md` covers BotFather setup and group permissions; functional scaffold in `functional/llm-telegram-ts/`
- [x] **Discord channel skill** (`channels/discord-ts/`) — discord.js v14, Node 22 Alpine, gateway WebSocket, IPC file bus, `channel.json` manifest; end-to-end verified (inbound → agent turn → reply)
- [x] **Microsoft Teams channel skill** (`channels/msteams-ts/`) — botbuilder v4 (`CloudAdapter`), Express v4 webhook on port 3978, `ConversationReference` store for proactive outbound, IPC file bus; builds clean (0 .NET + 0 TS errors); `SETUP.md` covers Azure Bot registration and HTTPS tunnel via ngrok or Traefik
- [x] **Signal channel skill** (`channels/signal-ts/`) — polls [signal-cli-rest-api](https://github.com/bbernhard/signal-cli-rest-api) via native Node.js 22 `fetch` (no extra deps), DM + group support, consecutive-error reconnect state, `TRIGGER_PATTERN` group gating; `SETUP.md` covers signal-cli-rest-api Docker setup, phone registration, and device linking; functional scaffold in `functional/llm-signal-ts/`
- [x] **Slack channel skill** (`channels/slack-ts/`) — @slack/bolt v3, Socket Mode (no port required), @mention + `TRIGGER_PATTERN` gating, mrkdwn replies chunked at 4000 chars, DM detection via channel_type `im`; `SETUP.md` covers app creation, OAuth scopes, Socket Mode App-Level Token; functional scaffold in `functional/llm-slack-ts/`
- [!] **iMessage channel skill** — **Blocked / Won't Fix** — requires macOS + iMessage access (BlueBubbles or similar); not feasible as a portable Docker container image
- [x] **Webhook / HTTP channel skill** (`channels/webhook-ts/`) — Express v4 on port 3979, optional `X-Webhook-Secret` auth, in-process ring buffer (max 50 per source) for pull delivery, optional `WEBHOOK_CALLBACK_URL` for push delivery, `GET /health` + `POST /message` + `GET /replies/:source`; `SETUP.md` covers ngrok tunneling, IFTTT/Zapier integration; functional scaffold in `functional/llm-webhook-ts/`
- [x] **`allowFrom` per-channel sender allowlist** — per-group sender allowlist stored in SQLite (`allow_from` column on `registered_groups`); enforced by `ChannelIpcBridge.PullMessagesAsync` before messages reach the orchestrator; configured via `groups register --allow-from` or managed with `groups allowlist add/remove/show/clear`

---

## 2. Routing & Trigger Logic

- [x] **`allowFrom` sender allowlist** — per-group sender allowlist; configure with `groups register --allow-from <ids>` (comma-separated, `*` = allow all) or manage live with `groups allowlist add/remove/show/clear --jid <jid> --sender <id>`
- [ ] **Approved-sender elevated mode** — certain senders get elevated command access
- [ ] **Mention-gating** — respond only when @mentioned in a group
- [ ] **Ack reactions** — send ✅/❌ emoji reaction on message receipt/failure
- [ ] **Group intro prompt** — send a greeting on the first trigger in a new group
- [ ] **Conversation labels** — classify chats as `personal / group / unknown`
- [ ] **Reply prefix config** — configurable prefix on outbound assistant messages
- [ ] **Per-group send policy** — rate limiting, max-length, etc.

---

## 3. In-Chat Directives (Inline Command Surface)

`/reset` and `/status` are implemented. Remaining directives listed below.

- [ ] `:model <name>` — inline model switch mid-conversation
- [ ] `:think high / low / off` — adjust reasoning level inline
- [ ] `/compact` — compress conversation history (token reduction)
- [x] `/reset` — clear session and start fresh (`TryHandleDirectiveAsync`; also accepts `!reset`; single-message only)
- [x] `/status` — show group name, folder, session, trigger pattern (`TryHandleDirectiveAsync`; also accepts `!status`; single-message only)
- [ ] `/models` — list available/allowed models
- [ ] `/elevated` / `/elevated off` — toggle elevated command access
- [ ] `:tools on / off` — toggle tool-call verbose output
- [ ] **Directive parser** — shared parsing layer for `:` and `/` prefixed commands (currently inline in `MessageOrchestrator.TryHandleDirectiveAsync`)

---

## 4. Authentication & Provider Management

netbot now relies on bot-container runtime credentials (`COPILOT_GITHUB_TOKEN` or BYOK provider keys such as `OPENAI_API_KEY`). These gaps apply if netbot later needs to own richer auth flows directly.

- [ ] **Multi-provider auth flows** — Anthropic, OpenAI, Copilot, Gemini, xAI, Minimax, Qwen, Chutes, etc. _(scope boundary)_
- [ ] **OAuth flows** _(scope boundary)_
- [ ] **Credential store** (`~/.netbot/credentials/` equivalent) _(scope boundary)_
- [ ] **Multi-profile support** _(scope boundary)_
- [ ] **`netbot login` interactive auth wizard** _(scope boundary)_
- [ ] **Model allowlist per-group / per-agent** — limit which models a group can use

---

## 5. Model Management

- [ ] **Model catalog / list** — `netbot models list`
- [ ] **Per-agent model override** — override default model for a specific group
- [ ] **Inline model picker in-chat** — fuzzy model selection from chat message
- [ ] **Model status in `doctor`** — report configured model and whether it's reachable
- [ ] **Default model CLI management** — `netbot models set`

---

## 6. Config System

netbot is currently env-var only. No persistent config file.

- [ ] **Config file** (`~/.config/netbot/config.json` or equivalent)
- [ ] **`netbot config set / get` CLI**
- [ ] **Per-channel config** — per-channel overrides stored and loaded at runtime
- [ ] **Per-group config file** — group-scoped settings beyond `RegisteredGroup` record
- [ ] **Config reload without restart** — SIGHUP or equivalent to reload config at runtime

---

## 7. Memory / Semantic Search

- [ ] **Vector embeddings** — index group/session memory with embedding model (OpenAI / Gemini / Voyage)
- [ ] **Hybrid search** — keyword + vector combined retrieval
- [ ] **Memory document manager** — atomic re-index, deduplication, chunking
- [ ] **Embedding token limits / chunking** — respect per-model context window limits
- [ ] **Session file sync** — write agent memory back to group folder for persistence across restarts

---

## 8. Hooks System

None of this exists in netbot today.

- [ ] **Pre/post message hooks** — run custom scripts before or after agent turn
- [ ] **Gmail hooks** — read inbox, trigger on email, send mail from agent
- [ ] **Internal hooks** — built-in filter hooks (e.g. content guardrails)
- [ ] **Plugin hooks** — hook registration surface for extensions
- [ ] **Hook status CLI** — `netbot hooks status`
- [ ] **Bundled default hooks**

---

## 9. Gateway / Daemon / API Server

- [x] **Singleton process lock** — `ProcessLockFile` writes `data/netbot.pid` (JSON: Pid, StartTime as FileTimeUtc, CreatedAt); checks live PID + start-time on acquire to detect PID recycle; auto-clears stale locks from dead PIDs; `AppDomain.ProcessExit` cleanup hook; `--force` flag to override; mirrors OpenClaw's `gateway-lock.ts` TCP-bind approach (see `docs/gateway/gateway-lock.md`)
- [ ] **WebSocket gateway server** — real-time event stream for connected clients
- [ ] **OpenAI-compatible REST API** — `/v1/chat/completions` served by netbot
- [ ] **ACP (Agent Communication Protocol) server** — structured agent request/response over HTTP
- [ ] **systemd daemon management** — install/start/stop as a system service on Linux
- [ ] **launchd daemon management** — install/start/stop as a LaunchAgent on macOS
- [ ] **`netbot daemon install / uninstall / restart`** CLI
- [ ] **Control UI** — local web-based admin and chat interface
- [ ] **Multi-node discovery and subscriptions** — register and discover sibling netbot nodes
- [ ] **Tailscale integration** — mesh network address binding
- [ ] **Config reload without restart** — live reload triggered by file change or signal

---

## 10. Sandbox / Container Execution

This is a meaningful architectural gap.

- [x] **Agent executes inside container** — `ContainerIsolationRuntime` now launches `containers/bot` image with `agent-runner/index.mjs`; request piped via stdin, structured NDJSON streamed back to the host, and the final result parsed from stdout; `NETBOT_BOT_CONTAINER_IMAGE` enables the path, with Copilot SDK auth handled via `COPILOT_GITHUB_TOKEN` or BYOK provider keys.
- [ ] **Per-agent sandbox image management** — pull / build / prune image per group
- [ ] **Browser sandbox** — sandboxed Chromium/Playwright available to agent
- [ ] **`netbot sandbox explain`** — explain what the sandbox for a group looks like
- [ ] **Docker image prune per-agent** — evict stale sandbox images, `doctor` warning
- [ ] **Sandbox security display** — show mount policy and namespace summary in `status`

---

## 11. Media Pipeline

Inbound media is still largely unimplemented at the orchestrator/runtime layer. Outbound staged asset delivery now exists on the channel protocol v2 transport path for Discord, but the wider media pipeline remains incomplete.

- [ ] **Audio transcription** — transcribe voice notes via Whisper before passing to agent
- [ ] **Image understanding** — attach inbound images to agent prompt (vision)
- [ ] **MIME detection** — detect and classify inbound media type
- [ ] **Media store / proxy** — download and cache inbound media locally
- [ ] **Inbound media staging into sandbox workspace** — place media files in group folder before agent turn
- [ ] **Audio TTS output** — synthesize agent text replies as audio messages
- [ ] **Link preview / URL understanding** — fetch and summarize URLs found in messages

---

## 12. Agent CRUD / Multi-Agent

- [x] **`spawn_agent` IPC** — `IpcProcessor.ProcessSpawnAgentAsync` creates ephemeral sub-agent group (folder `sub-{parent}-{name}`), copies parent `CLAUDE.md`, stores synthetic inbound message, registers ephemeral `RegisteredGroup` with `ParentFolder` + `AgentSessionId`, wakes group queue via `onGroupFolderReady`; SQLite migration `003_sub_agents` adds `parent_folder`, `is_ephemeral`, `agent_session_id` columns; `DeleteRegisteredGroupAsync` added to `INetbotStore`
- [x] **`report_result` IPC** — `IpcProcessor.ProcessReportResultAsync` looks up parent via `ParentFolder`, injects result as synthetic message into parent's queue, wakes parent, deletes ephemeral sub-agent registration when `IsEphemeral=true`
- [x] **MCP tools for sub-agent** — `containers/bot/mcp-tools/spawn-agent.ts`, `report-result.ts`, `send-to-agent.ts`: TypeScript CLI tools that write IPC task files from inside a bot container; `spawn-agent` returns `{ ok, syntheticJid, sessionId, subFolder }` JSON
- [x] **Session-scoped image pinning** — `IpcProcessor.BuildPinnedContainerConfigJson()` captures `NETBOT_CONTAINER_IMAGE` + `NETBOT_SKILL_CONTAINER_IMAGE` at spawn time into `ContainerConfigJson`; sub-agent uses frozen image tags for its entire lifetime even if a rolling deploy changes global env vars
- [x] **Sub-agent resource limits** — `LinuxContainerRunRequest` gains `MemoryLimit` + `CpuLimit` fields; `LinuxContainerRunner` emits `--memory`/`--cpus` flags; `ContainerIsolationRuntime` reads `NETBOT_SUBAGENT_MEMORY_LIMIT`/`NETBOT_SUBAGENT_CPU_LIMIT` for `sub-*` groups; wired into `docker-compose.template.yml` (default: `512m` memory)
- [x] **`netbot agents add / delete / list`** — manage multiple named agents via CLI
- [ ] **Per-agent config** — individual model, sandbox image, hooks, persona per agent
- [ ] **Agent identity** — configurable agent name and persona displayed in replies
- [ ] **Agent bindings** — map agents to specific channels or groups
- [ ] **Agent delivery tracking** — per-agent message delivery status
- [ ] **Agent via gateway** — call an agent remotely through the gateway API _(depends on gateway)_

---

## 13. Streaming Delivery

The `StreamTurnAsync` API exists but is not used at the delivery layer.

- [x] **Wire streaming into `MessageOrchestrator`** — `RunTurnWithStreamingAsync` consumes `StreamTurnAsync`; accumulates text chunks; falls back to `RunTurnAsync` when stream yields nothing (transparent for non-streaming runtimes)
- [x] **Wire streaming into `TaskSchedulerRunner`** — scheduled tasks now share the normalized runtime executor path used by message orchestration
- [x] **Heartbeat typing indicator** — `RunTypingHeartbeatAsync` re-asserts `SetTypingAsync(true)` every 5 s while model runs; cancelled on stream completion
- [ ] **Block-streaming policy** — buffer and flush on paragraph / code-block boundaries to avoid partial markdown renders
- [ ] **Chunk debouncing** — collapse rapid small chunks before sending to avoid message flooding

---

## 14. Doctor Depth

- [ ] **State integrity check** — detect orphaned sessions, cursor drift, missing group folders
- [ ] **Auth configuration validation** — verify AF endpoint is reachable and returns a valid response
- [ ] **Gateway / daemon health probe** — check if the gateway process is running (if applicable)
- [ ] **Update available check** — compare installed version to latest release
- [ ] **Security posture check** — validate key file permissions, env var exposure
- [ ] **Sandbox / Docker warning** — warn about stale images, suggest prune
- [ ] **Workspace validation** — verify group folders have expected memory files (`CLAUDE.md` equivalent)
- [ ] **Platform notes** — environment-specific hints (systemd linger, PATH issues, etc.)
- [ ] **Legacy config migration** — detect and offer to repair outdated config shapes

---

## 15. Onboarding

- [ ] **Interactive onboarding wizard** — guided channel + runtime + group setup, interactive prompts
- [ ] **Non-interactive / headless onboarding** — all options via flags (CI/scripted installs)
- [ ] **Remote / cloud-managed onboarding** — pull config from a remote source on first boot
- [ ] **Channel-gated onboarding** — block `run` until at least one channel and group are configured

---

## 16. Plugin / Extension System

- [ ] **Versioned plugin SDK / extension contracts** — stable public API for third-party extensions
- [ ] **Extension hot-loading** — load/reload extensions without full process restart
- [ ] **Plugin channel adapters** — channels provided by extension packages
- [ ] **Plugin hook registration** — hooks provided by extension packages
- [ ] **Extension workspace packages** — monorepo pattern for bundling extensions alongside core

---

## 17. Miscellaneous

- [x] **Inbound message debounce** — `GroupQueue.RunMessagesAsync` delays `EffectiveMessageDebounce` (default 600 ms, configurable via `NETBOT_MESSAGE_DEBOUNCE_MS`) before dispatching; burst `EnqueueMessageCheck` calls during the window are absorbed into one handler call; set to 0 to disable
- [ ] **Compact conversation** — programmatically summarize and truncate long session history
- [ ] **Session model / level overrides** — persist per-session model and reasoning-level settings across turns
- [ ] **`netbot send` with attachment** — attach a file or image to an outbound test message
- [ ] **Polls** — create and respond to poll messages
- [ ] **Uninstall / reset CLI** — `netbot uninstall` removes local state and daemon registration
- [ ] **Pairing CLI** — `netbot pair` for channel-level QR or link-based pairing flow

---

## 18. Agent Workspace Files

- [x] **`IWorkspaceContextLoader` interface** — `LoadAsync(groupFolder, isScheduledTask)` → `WorkspaceContextResult` (files, HasSoulFile, BootstrapConsumed); `WorkspaceFile` record with Name, Content, Truncated
- [x] **Core file injection (every turn)** — `AGENTS.md`, `SOUL.md`, `IDENTITY.md`, `USER.md`, `TOOLS.md` read from `groups/{groupFolder}/` and prepended as `# Workspace Context` preamble before the `<messages>` block
- [x] **SOUL.md persona instruction** — when present, preamble includes "embody its persona" instruction (matches OpenClaw `system-prompt.ts` behaviour)
- [x] **BOOTSTRAP.md one-shot** — read once on first run, then deleted; `BootstrapConsumed` flag returned; not included on subsequent loads
- [x] **HEARTBEAT.md scheduled-task gating** — included only when `isScheduledTask: true` (i.e. `TaskSchedulerRunner`); excluded from regular message turns
- [x] **Daily memory injection** — `memory/{today}.md` + `memory/{yesterday}.md` appended after core files when present
- [x] **Per-file truncation** — files longer than 20 000 chars are trimmed with `\n\n[... truncated ...]` marker; `WorkspaceFile.Truncated` flag set
- [x] **Orchestrator wiring** — `MessageOrchestrator` accepts `IWorkspaceContextLoader?`; loads workspace and builds preamble before each group turn
- [x] **Scheduler wiring** — `TaskSchedulerRunner` accepts `IWorkspaceContextLoader?`; loads workspace with `isScheduledTask: true` before executing scheduled tasks
- [x] **Default file seeding** — `RuntimeFoldersBootstrapper.SeedGroupWorkspaceAsync` creates `AGENTS.md`, `SOUL.md`, `IDENTITY.md`, `USER.md` and `memory/` sub-directory if missing when a group is registered; never overwrites existing files
- [x] **Backward compat** — all new constructor params are nullable/optional; existing tests and callers pass unchanged
- [ ] **`BOOT.md`** — optional startup-time context file (OpenClaw loads this every turn, distinct from `AGENTS.md`; not yet modelled separately)
- [ ] **Workspace file editor CLI** — `netbot workspace edit {file}` to open or display workspace files from the CLI
- [ ] **Memory write-back tooling** — agent-facing tool/IPC to append or update `memory/YYYY-MM-DD.md`

---

## 19. Tools & Skills — Multi-Agent Execution

> OpenClaw's pattern: (1) compact skill list (name + description) injected into system prompt; agent reads SKILL.md on demand, executes via bash tool; (2) `sessions_spawn` and `sessions_send` TypeScript tools registered with agent SDK for sub-agent coordination.
> Netbot's compatible pattern: (1) `AutoSkillPromptAugmentor` injects skills manifest as `<available_skills>` XML block in preamble + best-match `[AUTO_SKILL_HINT]` for pre-execution; (2) `/agent-tools/` TypeScript IPC scripts available in bot container for agent-to-agent coordination via bash exec tool.

- [x] **Per-group skill loading** — `SkillDefinitionLoader.LoadValidDefinitionsAsync(rootPath, groupFolder?)` scans `{rootPath}/skills/` (global) and `{rootPath}/groups/{groupFolder}/skills/` (per-group) and merges results; missing per-group dir is a no-op
- [x] **`AutoSkillPromptAugmentor` per-group** — `GetSkillManifestAsync(groupFolder?)` and `AugmentPromptAsync(basePrompt, intentText, groupFolder?)` accept optional groupFolder; per-folder TTL cache keyed by folder name (empty string = global-only)
- [x] **`ISkillPromptAugmentor` interface updated** — both methods gain optional `string? groupFolder = null` parameter with backward-compatible defaults
- [x] **Skills catalog in agent context** — `BuildWorkspacePreamble` injects `<available_skills>` XML block into the system prompt preamble on every turn; includes name, description, runtime, entry_point per skill; both `MessageOrchestrator` and `TaskSchedulerRunner` pass `groupFolder` to `GetSkillManifestAsync`
- [x] **mcp-tools in bot container** — `containers/bot/Dockerfile` copies `mcp-tools/` to `/agent-tools/`; `tsx` was already installed; agent can run `tsx /agent-tools/spawn-agent.ts`, `send-to-agent.ts`, `report-result.ts` via bash exec tool
- [x] **`send_to_agent` IPC handler** — `IpcProcessor.ProcessTaskAsync` dispatches `case "send_to_agent"` → `ProcessSendToAgentAsync`; looks up target by folder name, stores synthetic `NewMessage` addressed to target JID, calls `onGroupFolderReady(targetFolder)` to wake the queue
- [x] **`send-to-agent.ts` fixed** — rewrote to write a `send_to_agent` task to the SOURCE group's `data/ipc/{groupFolder}/tasks/` dir (not the target's messages dir); uses `spawnName` = target folder, `spawnPrompt` = message text; drops the broken `--jid` arg that tried to route through the outbound channel layer
- [x] **Default TOOLS.md with agent-to-agent docs** — `RuntimeFoldersBootstrapper.DefaultToolsMd()` now documents all three IPC tools (`spawn-agent`, `send-to-agent`, `report-result`) with exact invocation examples, so every new group workspace ships with the spawn protocol
- [x] **6 new tests (119 total)** — `SkillDefinitionLoaderTests`: per-group merge, global-only when no folder, missing dir is no-op; `IpcProcessorTests`: send_to_agent delivers inbound message + wakes queue, no-ops on unknown folder, no-ops on missing fields
- [ ] **Per-group skill validation CLI** — `netbot skills validate --group <folder>` to surface broken per-group skill manifests
- [ ] **Skill execution via IPC** — extend `SkillExecutionRuntimeDecorator` to pass `request.GroupFolder` so per-group skills can be pre-executed (currently only global path is searched)
- [ ] **Skill directory seeding** — `RuntimeFoldersBootstrapper.SeedGroupWorkspaceAsync` could create `skills/` sub-dir with an example SKILL.md so users know where to put group-specific skills

---

## 20. Autonomous Multi-Agent Execution Parity

> **Context:** §12/§17/§19 established the IPC scaffolding (spawn_agent, report_result, send_to_agent) and skill injection. This section covers the three concrete gaps blocking truly autonomous parallel agent operation comparable to OpenClaw's `sessions_spawn` + persistent agent model.

### Gap A — Skill scripts unreachable from inside the bot container

Skills are listed in the preamble (agent *knows* they exist) but the agent **cannot execute them** — the bot container only mounts the group folder (`/workspace/groups/{groupFolder}`). Global skills at `{rootPath}/skills/` are not mounted.

- [ ] **Mount global skills dir read-only into bot container** — `ContainerIsolationRuntime.RunAgentInContainerAsync` adds `new ContainerMount(Path.Combine(rootPath, "skills"), "/workspace/skills", ReadOnly: true)` alongside the existing group mount; agent can then run `tsx /workspace/skills/{skill}/main.ts` or equivalent via bash exec tool
- [ ] **Mount per-group skills dir into bot container** — `groups/{groupFolder}/skills/` is already accessible through the group folder mount at `/workspace/groups/{groupFolder}/skills/`; update TOOLS.md docs to document both paths
- [ ] **Fix `SkillExecutionRuntimeDecorator` to pass `groupFolder`** — pre-execution keyword matching currently searches only the global skills path; thread `request.GroupFolder` through to `SkillDefinitionLoader` so per-group skills are also candidates for pre-execution (pending §19 item)
- [ ] **Update default TOOLS.md** — document the in-container paths (`/workspace/skills/` for global, `/workspace/groups/{groupFolder}/skills/` for per-group) so agents know where to find and execute skill scripts

### Gap B — Agents are ephemeral, not persistent/named

Sub-agents created by `spawn_agent` IPC are one-shot: they run one task, call `report_result`, and are deleted. OpenClaw agents are long-lived, named, persistent sessions that hold context across turns and can be assigned tasks independently.

- [ ] **`netbot agents add`** — registers a named persistent agent: `netbot agents add --name researcher --model claude-3-5-sonnet --persona "..."` creates `groups/{name}/` with seeded workspace files, registers a non-ephemeral `RegisteredGroup` entry; no channel binding required at creation
- [ ] **`netbot agents list`** — lists all registered named agents with their folder, model, status (active/idle), and last-active timestamp
- [ ] **`netbot agents delete`** — removes a named agent registration and optionally its workspace folder
- [ ] **Per-agent config** — each named agent gets its own AGENTS.md, SOUL.md, skills sub-dir, optional model override; `RuntimeFoldersBootstrapper.SeedGroupWorkspaceAsync` is reused for initial file seeding
- [ ] **Agent bindings** — optional: bind a named agent to a channel/group so it receives messages independently from the main group; stored as a channel JID column on `registered_groups`
- [ ] **CLI: `netbot agents add/delete/list`** — wired into `Program.cs` similar to existing `groups register/list` commands

### Gap C — No orchestrated task lifecycle (assign → monitor → collect)

The current spawn protocol is fire-and-forget. A coordinating agent has no way to check if a sub-agent is still running, receive mid-task progress, or assign tasks from a queue to idle agents.

- [ ] **Agent status IPC** — sub-agent writes a `status.json` to its IPC dir on each turn completion (`{ folder, status: "running"|"idle"|"done", lastUpdated }`); host `IpcProcessor` or a polling helper can expose this
- [ ] **Task queue per named agent** — named persistent agents can receive tasks via `send_to_agent` (already works) but also via `tasks/` IPC (`schedule` task type) so the orchestrator can queue work independent of inbound messages
- [ ] **`check-agent-status.ts` mcp-tool** — new `/agent-tools/check-agent-status.ts` CLI: reads `status.json` for a target agent folder, returns `{ ok, status, lastUpdated }` so a coordinating agent can poll state before assigning more work
- [ ] **Completion notification back-channel** — when a named (non-ephemeral) agent finishes a task, it optionally writes a `notify` IPC file to the requester's IPC dir (vs. `report_result` which deletes the agent); the coordinating agent receives the result as a synthetic inbound message and can dispatch the next task
- [ ] **Parallel task dispatch docs** — update default TOOLS.md with an orchestration pattern: spawn N named agents, assign tasks via `send-to-agent`, poll via `check-agent-status`, collect results via inbound synthetic messages

---

## Priority Reference

**Completed this phase (tools & skills + per-group skills + send_to_agent IPC):**
- ✅ Per-group skill loading in `SkillDefinitionLoader` + `AutoSkillPromptAugmentor` + `ISkillPromptAugmentor` interface (§19)
- ✅ Skills catalog (`<available_skills>`) injected into every agent preamble via `BuildWorkspacePreamble`; `groupFolder` threaded through `MessageOrchestrator` + `TaskSchedulerRunner` (§19)
- ✅ `mcp-tools/` copied to `/agent-tools/` in bot container — agent can use `spawn-agent`, `send-to-agent`, `report-result` via bash exec (§19)
- ✅ `send_to_agent` IPC handler in `IpcProcessor`; `send-to-agent.ts` rewrote to use task bus not message bus (§19)
- ✅ Default `TOOLS.md` documents full agent-to-agent spawn protocol for new group workspaces (§19)
- ✅ 119 tests passing (14 Core + 85 Infrastructure + 20 Integration)

**Completed previous phase (bot-container execution + singleton lock):**
- ✅ `ContainerIsolationRuntime` executes agent inside `netbot-bot` container via `agent-runner/index.mjs` stdin/stdout (§10)
- ✅ Singleton `ProcessLockFile` PID guard; `--force` override; `AppDomain.ProcessExit` cleanup (§9)
- ✅ 113 tests passing (14 Core + 79 Infrastructure + 20 Integration)

**Completed previous phase (multi-agent foundation + deploy infrastructure):**
- ✅ Channel-skill architecture, IPC bridge, port mapping (§1 core infra)
- ✅ `netbot channels list/enable/disable/restart/logs`
- ✅ `netbot doctor` channel checks
- ✅ All channel skills: Discord, Teams, WhatsApp, Telegram, Signal, Slack, Webhook
- ✅ `allowFrom` per-group sender allowlist (§1/§2)
- ✅ `spawn_agent` + `report_result` IPC handlers + MCP tools (§12)
- ✅ Session-scoped sub-agent image pinning (§12)
- ✅ Sub-agent resource limits `--memory`/`--cpus` (§12 / §10)
- ✅ Docker deploy infrastructure: 3-image build, `deploy.ps1`, `docker-compose.template.yml`, `version.ps1`
- ✅ `docs/release-checklist.md`, `docs/local-development.md`, README deploy section
- ✅ Streaming delivery + typing heartbeat in `MessageOrchestrator` (§13)
- ✅ `/reset` + `/status` in-chat directives (§3)
- ✅ Inbound message debounce `NETBOT_MESSAGE_DEBOUNCE_MS` (§17)
- ✅ Agent workspace file injection: AGENTS.md / SOUL.md / IDENTITY.md / USER.md / TOOLS.md / BOOTSTRAP.md / HEARTBEAT.md / memory/ (§18)
- ✅ `RuntimeFoldersBootstrapper.SeedGroupWorkspaceAsync` default file seeding (§18)
- ✅ 100 tests passing (Core + Infrastructure + Integration)

**Next highest impact (autonomous multi-agent parity — §20):**
1. **Gap A — Mount global skills dir into bot container** (`ContainerIsolationRuntime` + fix `SkillExecutionRuntimeDecorator`) — agents can see skills but can't run them yet
2. **Gap B — Named persistent agents** (`netbot agents add/delete/list`, per-agent config, non-ephemeral registration) — enables parallel autonomous agent pools
3. **Gap C — Task lifecycle** (`check-agent-status.ts` mcp-tool, completion back-channel, parallel dispatch docs) — enables orchestrator to assign, monitor, and collect from independent agents

**Next highest impact (real-world group chat usability):**
4. Media handling: voice notes + images (§11)
5. Live E2E test of Teams channel skill (§1)
6. `:model` inline switch + remaining directives (§3)

**Architecture (constrain growth if ignored):**
7. Config file / per-group config (§6)
8. Gateway / daemon / API server (§9)

**Scope boundary (deliberately deferred):**
- Full OAuth / multi-provider auth §4
- Memory / vector index §7
- Hooks system §8
- Plugin SDK §16
