# Netbot Enterprise — Installation, Configuration & Support

> **Status:** This document describes the planned enterprise deployment surface and
> configuration model. The supported implementation today is the local .NET and
> Docker Compose workflow documented in `README.md`, `docs/local-development.md`,
> and `docs/release-checklist.md`. Examples marked “coming” or “planned” are not
> currently available commands.

## Installation Paths

### Path 1: Docker Compose (Recommended for Production)

The simplest path to a running platform. Everything is containerized.

```bash
# Download the compose file
curl -fsSL https://raw.githubusercontent.com/TrueCodePoet/netbot-public/main/docker-compose.template.yml -o docker-compose.template.yml

# Copy and edit the environment file
cp .env.example .env
nano .env   # Set ANTHROPIC_API_KEY, etc.

# Start the platform
docker compose up -d

# Check health
docker compose ps
curl http://localhost:5225/healthz
```

**What starts:**
| Service | Container | Port |
|---|---|---|
| netbot.Api | `netbot-api` | 5225 |
| netbot.Web | `netbot-web` | 5256 |
| netbot.App | `netbot-app` | — |
| SQLite data | `netbot-data` volume | — |

**First run:**
After the containers start, visit `http://localhost:5256/setup` to complete bootstrap.

---

### Path 2: Native .NET (Recommended for Development)

```bash
# Prerequisites: .NET 10 SDK, Docker Desktop

# Clone the repo
git clone https://github.com/.../netbot.git
cd netbot

# Copy and edit environment
cp functional/.env.example functional/.env.local
# Edit: set your API keys and credentials

# Start the local plane
./scripts/restart-local-plane.ps1        # Windows
./scripts/restart-local-plane.ps1        # Windows PowerShell; Linux/macOS script is planned

# The setup wizard is planned; use the documented CLI setup flow for now.
dotnet run --project src/netbot.App -- setup
```

---

### Path 3: Remote Agent Node Only

For machines that will only run agent containers, not the full platform:

```bash
# Prerequisites: .NET 10 runtime, Docker

# Install
# Remote-node installation is planned and no install-node.sh is currently published.

# Register with your control plane
netbot-node --control-plane https://your-netbot-instance.com \
            --token <registration-token-from-ui>

# As a systemd service (Linux)
netbot-node install-service
systemctl enable --now netbot-node
```

---

## First-Run Setup Wizard

After installation, the setup wizard (`/setup` in the Web UI or `netbot setup` in CLI) guides through:

### Step 1: Create First Admin Account
- Enter the one-time install token (printed to console on first start)
- Set display name and generate API key
- Copy and store the API key (shown once)

### Step 2: Configure Credentials
- Anthropic API key / auth token
- GitHub Copilot token (if using Copilot runtime)
- OpenAI API key (if using OpenAI-compatible runtime)
- Wizard validates each credential immediately

### Step 3: Create Your First Agent
- Agent name and folder name (auto-suggested)
- Choose runtime: Claude / Copilot / OpenAI
- Choose model (list populated based on credential)
- Edit initial persona (SOUL.md with a starter template)
- Optionally upload existing SOUL.md

### Step 4: Connect a Channel
- Pick channel type (Discord, Webhook, Slack, Teams, custom...)
- Fill in settings form (generated from channel manifest)
- Enter secrets
- Test the connection

### Step 5: Done
- Summary of what was created
- Links to: agent page, channel status, documentation
- Quick start tips

---

## Configuration Reference

### Environment Variables

| Variable | Required | Default | Description |
|---|---|---|---|
| `NETBOT_DATA_DIR` | No | `.` | Root data directory |
| `NETBOT_CONTROL_BIND` | No | `127.0.0.1` | API bind address |
| `NETBOT_CONTROL_PORT` | No | `5225` | API port |
| `NETBOT_WEB_BIND` | No | `0.0.0.0` | Web UI bind address |
| `NETBOT_WEB_PORT` | No | `5256` | Web UI port |
| `NETBOT_CONTROL_BOOTSTRAP_TOKEN` | Yes (first run) | — | Bootstrap token for initial admin creation |
| `NETBOT_CONTROL_JWT_SIGNING_KEY` | Yes | — | JWT signing key (min 32 chars) |
| `NETBOT_BOT_CONTAINER_IMAGE` | Yes | `netbot-bot:local` | Agent bot container image |
| `NETBOT_CONTAINER_GUARD_MODE` | No | `off` | Container isolation guard (`on`/`off`) |
| `NETBOT_CONTAINER_CLI` | No | `docker` | Container runtime (`docker`/`podman`) |
| `ANTHROPIC_API_KEY` | Conditional | — | Anthropic API key (for Claude runtime) |
| `ANTHROPIC_AUTH_TOKEN` | Conditional | — | Anthropic auth token (preferred over API key) |
| `ANTHROPIC_AUTH_TOKEN_FILE` | Conditional | — | File-backed auth token |
| `COPILOT_GITHUB_TOKEN` | Conditional | — | GitHub token (for Copilot runtime) |
| `OPENAI_API_KEY` | Conditional | — | OpenAI API key |
| `NETBOT_AUDIT_RETENTION_DAYS` | No | `90` | Audit log retention in days |
| `NETBOT_LOG_LEVEL` | No | `Information` | Logging level |

All variables support `_FILE` suffix for Docker secrets / file-backed values:
`ANTHROPIC_API_KEY_FILE=/run/secrets/anthropic-key`

### docker-compose.yml (reference)

```yaml
version: "3.9"
services:
  api:
    image: netbot:latest
    command: ["dotnet", "netbot.Api.dll"]
    ports: ["5225:5225"]
    volumes:
      - netbot-data:/data
    environment:
      NETBOT_DATA_DIR: /data
      NETBOT_CONTROL_PORT: "5225"
      NETBOT_CONTROL_JWT_SIGNING_KEY: "${NETBOT_CONTROL_JWT_SIGNING_KEY}"
      NETBOT_CONTROL_BOOTSTRAP_TOKEN: "${NETBOT_CONTROL_BOOTSTRAP_TOKEN}"
      ANTHROPIC_API_KEY_FILE: /run/secrets/anthropic-key
    secrets:
      - anthropic-key

  web:
    image: netbot:latest
    command: ["dotnet", "netbot.Web.dll"]
    ports: ["5256:5256"]
    environment:
      NETBOT_CONTROL_API_BASE_URL: "http://api:5225/"
      ASPNETCORE_URLS: "http://0.0.0.0:5256"

  app:
    image: netbot:latest
    command: ["dotnet", "netbot.App.dll", "run", "--force"]
    volumes:
      - netbot-data:/data
      - /var/run/docker.sock:/var/run/docker.sock
    environment:
      NETBOT_DATA_DIR: /data
      NETBOT_CONTROL_API_BASE_URL: "http://api:5225/"
      NETBOT_BOT_CONTAINER_IMAGE: "netbot-bot:local"

volumes:
  netbot-data:

secrets:
  anthropic-key:
    file: ./secrets/anthropic-key.txt
```

---

## Upgrade Path

### Docker Compose
```bash
docker compose pull
docker compose up -d
# Schema migrations run automatically on API startup
```

### Native
```bash
git pull
dotnet build
# Restart the plane
./scripts/restart-local-plane.ps1
```

### Schema Migrations
The platform uses sequential SQL migration files:
```
src/netbot.Infrastructure/Storage/Migrations/
  001_initial.sql
  002_rbac.sql
  003_skill_catalog.sql
  004_remote_agents.sql
  ...
```
Migrations are applied automatically on startup in order. Each migration is idempotent. Downgrades are not supported — take a data backup before upgrading.

### Version Compatibility
- The `NETBOT_SCHEMA_VERSION` header is returned by `/healthz`
- Nodes report their own version in heartbeat; the control plane logs a warning if versions diverge by more than one minor version
- Breaking changes increment the minor version and are documented in `CHANGELOG.md`

---

## Health & Doctor

### Health Check Endpoint
```
GET /healthz
{
  "status": "healthy",
  "schemaVersion": "2025.3",
  "uptime": 3600,
  "checks": {
    "database": "healthy",
    "orchestrator": "healthy",
    "channels": { "discord-ts--discord-jarvis": "connected" },
    "remoteNodes": { "node_abc123": "connected" }
  }
}
```

### Doctor Command
```bash
netbot doctor
```

Checks:
- Database connectivity and migration version
- All required environment variables present
- Credential validity (makes test call to each configured provider)
- Bot container image exists and is pullable
- All registered channel containers are healthy
- All remote nodes are connected and heartbeating
- Skill catalog integrity (file hashes match DB records)
- IPC directories are writable
- Disk space (warning at <1GB free)

### Web UI: System Health Page
- All doctor checks run on demand or automatically every 5 minutes
- Each check shows: pass/warn/fail + details + suggested fix
- "Run Doctor" button triggers immediate full check
- Failed checks highlighted in Dashboard attention items

---

## Backup & Recovery

### What to Back Up
| Item | Location | Frequency |
|---|---|---|
| Database | `{NETBOT_DATA_DIR}/store/messages.db` | Daily minimum |
| Agent workspaces | `{NETBOT_DATA_DIR}/groups/` | On every agent file change |
| Skill catalog | `{NETBOT_DATA_DIR}/skills/catalog/` | Weekly or on publish |
| Secrets | Environment / Docker secrets | Stored externally, not in DB |
| Config | `server-plane.local.json` | On every change |

### Backup Command (Docker)
```bash
docker run --rm -v netbot-data:/data -v $(pwd)/backup:/backup \
  alpine tar czf /backup/netbot-$(date +%Y%m%d).tar.gz /data
```

### Recovery
1. Stop the platform
2. Restore database file
3. Restore agent workspaces
4. Start the platform — migrations run if needed

---

## Security Hardening

### For Production Deployments

1. **Use file-backed secrets** — never pass API keys as plain env vars in production
   ```
   ANTHROPIC_API_KEY_FILE=/run/secrets/anthropic-key
   ```

2. **Bind API to localhost only** — put a reverse proxy (nginx, Caddy) in front
   ```
   NETBOT_CONTROL_BIND=127.0.0.1
   ```

3. **Use TLS** — terminate SSL at the reverse proxy
   ```nginx
   server {
     listen 443 ssl;
     location / { proxy_pass http://127.0.0.1:5256; }
   }
   ```

4. **Rotate JWT signing key** — use a strong random value (min 64 chars)
   ```bash
   openssl rand -hex 64
   ```

5. **Enable container guard** — validates container isolation on startup
   ```
   NETBOT_CONTAINER_GUARD_MODE=on
   ```

6. **Principle of least privilege for RBAC** — don't give Operator role to everyone

7. **Audit log review** — set up alerting for unexpected `rbac.*` or `user.*` audit events

---

## Support

### Log Locations
| Process | Log Path |
|---|---|
| netbot.Api | `build/runtime-logs/netbot-api.stdout.log` |
| netbot.Web | `build/runtime-logs/netbot-web.stdout.log` |
| netbot.App | `build/runtime-logs/netbot-app.stdout.log` |
| Channel containers | `docker logs netbot-channel-{channelId}--{endpointId}` |

### Log Streaming (Web UI)
The Web UI Logs page provides live log tailing per process. Filter by level (Info/Warn/Error) and search by text.

### Support Tiers
| Tier | Description |
|---|---|
| Self-service | Documentation, doctor command, GitHub issues |
| Community | GitHub Discussions |
| Enterprise | (future) SLA-backed support, private channel |

### Filing a Bug Report
Run `netbot doctor --export` to generate a redacted diagnostic bundle (no secrets, no message content) and attach to the GitHub issue.
