# netbot Deployment Plan

Last Updated: 2026-02-19

Status legend:
- [x] Complete
- [~] In Progress
- [ ] Not Started
- [!] Blocked

Reference: see `docs/release-checklist.md` for per-release operator steps.

---

## Design Principles

1. **Binary and data are always separate.** The binary (`/opt/netbot/`) is immutable and versioned; data (`/var/netbot/` or a named Docker volume) is persistent and never touched by a redeploy.
2. **Build happens inside Docker.** Multi-stage Dockerfile: SDK stage compiles → runtime-deps stage runs. No `dotnet publish` step required on the host.
3. **One script to deploy.** `scripts/deploy.ps1` drives the full cycle: version tag → Docker build → compose generation → optional push.
4. **Mirrors OpenClaw's pattern.** `NETBOT_DATA_DIR` ≡ `OPENCLAW_STATE_DIR`. Docker socket mount for DinD agent containers. Named volume for data persistence.
5. **Three images, one compose.** Host (`netbot`), agent runtime (`netbot-bot`), skill runtime (`netbot-skills`). All tagged with the same version string.
6. **Backwards compatible.** `NETBOT_DATA_DIR` falls back to `cwd` when unset — existing `dotnet run` dev workflows are unaffected.

---

## Production Folder Layout (target)

```
/opt/netbot/              ← binary layer (baked into image, never a volume)
  netbot                  ← self-contained published binary
  version.txt             ← e.g. "2026.02.19-r1"
  containers/
    bot/Dockerfile
    skills/Dockerfile

/var/netbot/              ← data layer (named volume, never touched by redeploy)
  groups/
    main/
      CLAUDE.md
  store/
    messages.db
  data/
    ipc/
      channels/
  channels/               ← channel manifests + skill credentials
  skills/
  .env                    ← secrets: API keys, tokens
```

---

## Phase 1 — Data/Binary Separation (source + config)

- [x] **`NETBOT_DATA_DIR` env var** — `Program.cs` reads `NETBOT_DATA_DIR` env var and falls back to `Directory.GetCurrentDirectory()` when unset; all rootPath usages flow through this single variable. Backwards-compatible for `dotnet run` dev.
- [ ] **Smoke-test locally** — set `NETBOT_DATA_DIR` to a temp dir, run `dotnet run`, verify runtime folders are created there, not in `src/netbot.App/`.

---

## Phase 2 — Docker Images

- [x] **Multi-stage `Dockerfile` (host)** — Stage 1: `dotnet/sdk:10.0` compiles and publishes self-contained `linux-x64` binary. Stage 2: `dotnet/runtime-deps:10.0` (~200 MB, no SDK) copies binary + `containers/` folder, sets `NETBOT_DATA_DIR=/data`, exposes port 5057.
- [x] **`containers/bot/Dockerfile` update** — Slim `node:22-bookworm-slim` base. Installs python3, tsx, docker CLI only. Non-root `agent` user.
- [x] **`containers/skills/Dockerfile`** — `dotnet/sdk:10.0` (bookworm) base with python3 + Node/tsx. Non-root `skill` user. No agent framework code.
- [x] **`.dockerignore`** — Excludes `bin/`, `obj/`, `tests/`, `functional/`, `docs/`, data dirs from the build context.
- [x] **Local image builds** — `netbot:2026.02.19-r1`, `netbot-bot:2026.02.19-r1`, `netbot-skills:2026.02.19-r1` all succeed. Fixed: added `gnupg` to bot image for Docker repo keyring; changed skills base from `dotnet/sdk:10.0-bookworm-slim` (no such tag) to `dotnet/sdk:10.0`; added `<AssemblyName>netbot</AssemblyName>` to `netbot.App.csproj` so the published single-file binary is named `netbot` (matches ENTRYPOINT).
- [x] **Container smoke test** — `docker run --rm -e NETBOT_DATA_DIR=/data -v netbot-smoke:/data netbot:2026.02.19-r1 status` exits 0, prints `Chats: 0 / Registered groups: 0 / Sessions: 0 / Due tasks: 0`, confirms volume and binary work correctly.

---

## Phase 3 — Compose + Setup Script

- [x] **`docker-compose.template.yml`** — Parameterised compose (uses `${NETBOT_VERSION}`, `${NETBOT_DATA_DIR}`, `${NETBOT_GATEWAY_PORT}`, `${OPENAI_API_KEY}`, etc.). Three services: `netbot` (host), volumes: `netbot-data`. Bot/skill images referenced by version tag, pulled on demand.
- [x] **`scripts/deploy.ps1`** — Single entry point:
  1. Compute version (`scripts/version.ps1` output or `--version` override)
  2. `docker build` host image → tag `netbot:$version` + `netbot:latest`
  3. `docker build` bot image → tag `netbot-bot:$version` + `netbot-bot:latest`
  4. `docker build` skills image → tag `netbot-skills:$version` + `netbot-skills:latest`
  5. Substitute version into compose template → write `dist/docker-compose.yml`
  6. Write `dist/version.txt`
  7. If `--push` and `$env:NETBOT_REGISTRY` set → `docker push` all three images
  8. Print next-step instructions
- [x] **`scripts/version.ps1`** — Computes version string: latest git tag if clean, else `YYYY.MM.DD-dev`. Emits to stdout.
- [x] **End-to-end deploy dry run** — `scripts/deploy.ps1 -Version "2026.02.19-r1"` ran live; all 3 images built from cache, `dist/version.txt` and `dist/docker-compose.yml` written. `-DryRun` flag also validated.

---

## Phase 4 — Release Docs

- [x] **`docs/release-checklist.md`** — Full operator checklist: tag → `deploy.ps1 --push` → `scp dist/docker-compose.yml` → `docker compose pull && up -d` → health check → smoke test → rollback procedure.
- [x] **`docs/local-development.md`** — Four local dev paths: plain `dotnet run`, `dotnet run` with `NETBOT_DATA_DIR` + runtime service (`run-local.ps1`), Docker Compose (full stack), and containerized-bot (DinD). Includes test commands, folder layout, and IPC debugging tip.
- [x] **`README.md` deployment section** — "Self-hosting with Docker Compose" section added before Notes for operators: build commands, server deploy, env vars table, version scheme, link to `docs/release-checklist.md`.

---

## Phase 5 — Sub-Agent Deployment Considerations

- [x] **Ephemeral agent containers** — `spawn_agent` IPC handler creates `groups/sub-{parent}-{name}/` under `NETBOT_DATA_DIR`, registers an ephemeral group (same rootPath → inherits the data dir automatically). `report_result` handler deletes the registration and folder record; the orchestrator never schedules the group again.
- [x] **Session-scoped image pinning** — `IpcProcessor.BuildPinnedContainerConfigJson()` captures `NETBOT_CONTAINER_IMAGE` and `NETBOT_SKILL_CONTAINER_IMAGE` at spawn time and stores them in the sub-agent's `ContainerConfigJson`. The `ContainerExecutionConfigResolver` resolves these per-group overrides so even if a rolling deploy changes the global env vars, the in-flight sub-agent continues with its original images.
- [x] **Resource limits** — Added `MemoryLimit` + `CpuLimit` fields to `LinuxContainerRunRequest`; `LinuxContainerRunner` emits `--memory` / `--cpus` flags when set. `ContainerIsolationRuntime` reads `NETBOT_SUBAGENT_MEMORY_LIMIT` and `NETBOT_SUBAGENT_CPU_LIMIT` for groups whose folder starts with `sub-` and applies them to the guard container run. Both vars are wired into `docker-compose.template.yml` (defaults: `512m` memory, no CPU cap).

---

## Environment Variables Reference

| Variable | Default | Purpose |
|---|---|---|
| `NETBOT_DATA_DIR` | `cwd` | Root of all persistent data (groups, store, ipc, channels) |
| `NETBOT_BOT_EXECUTION_MODE` | _(unset)_ | Set to `container` to enable DinD container isolation |
| `NETBOT_BOT_CONTAINER_IMAGE` | `netbot-bot:local` | Image for per-group agent containers |
| `NETBOT_BOT_CONTAINER_DOCKERFILE` | `containers/bot/Dockerfile` | Build source if image not found |
| `NETBOT_DIND_MODE` | _(unset)_ | Set to `socket` to mount Docker socket |
| `NETBOT_DIND_SOCKET` | `/var/run/docker.sock` | Docker socket path for DinD |
| `NETBOT_CONTAINER_IMAGE` | _(unset)_ | Guard/skill container image |
| `NETBOT_GATEWAY_PORT` | `5057` | HTTP health/status port |
| `NETBOT_SUBAGENT_MEMORY_LIMIT` | _(unset)_ | Memory cap for sub-agent guard containers (e.g. `512m`, `2g`) |
| `NETBOT_SUBAGENT_CPU_LIMIT` | _(unset)_ | CPU fraction cap for sub-agent guard containers (e.g. `0.5`) |
| `OPENAI_API_KEY` | _(required)_ | LLM provider key |
| `ANTHROPIC_API_KEY` | _(optional)_ | Alternative LLM provider key |

---

## Version Scheme

`YYYY.MM.DD[-rN]`  — same as OpenClaw.

- `2026.02.19` — first build of the day (clean git tag)
- `2026.02.19-r2` — second release same day
- `2026.02.19-dev` — untagged / dirty working tree (never deployed to prod)

Tag format: `v2026.02.19` (with `v` prefix for git, without in Docker tags and `version.txt`).
