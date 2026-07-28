# Netbot Enterprise — Skill Catalog

## Overview

The skill catalog is a shared library of skills available across the entire platform. Any agent workspace can publish a skill to the catalog, and any agent can discover and install it. Skills in the catalog are versioned, described, and gated — they declare their own requirements (environment variables, binaries, permissions) and only activate when those requirements are met.

This is inspired by OpenClaw's ClawHub model but fully self-hosted — no external registry, no cloud dependency.

---

## Skill Types

### Instruction Skills (SKILL.md only)
A markdown file that provides the agent with a named capability description. No executable code.

```
skills/
  summarize-thread/
    SKILL.md
```

`SKILL.md` frontmatter:
```yaml
---
name: summarize-thread
version: 1.0.0
description: Summarizes a conversation thread into bullet points
tags: [productivity, communication]
requires:
  env: []
  bins: []
---
```

### Executable Skills (SKILL.md + code)
A skill backed by executable code. The agent can invoke it as a tool call.

```
skills/
  web-search/
    SKILL.md
    index.ts        # TypeScript entry point
    package.json
```

or

```
skills/
  data-analysis/
    SKILL.md
    run.py          # Python entry point
    requirements.txt
```

The runtime detects the entry point by convention:
- `index.ts` / `index.js` → Node.js execution
- `run.py` → Python execution
- `run.sh` → Shell execution
- `run` (binary, no extension) → Direct execution

### Composite Skills
A skill that wraps other skills or calls external APIs. Declared via frontmatter, no custom code needed.

```yaml
---
name: morning-briefing
version: 1.0.0
description: Fetches weather, calendar events, and top news
tags: [productivity, briefing]
requires:
  env: [WEATHER_API_KEY, CALENDAR_API_KEY]
  skills: [get-weather, get-calendar, get-news]
---
```

---

## Skill Discovery (Load-time Gating)

When the orchestrator builds an agent's capability prompt, it evaluates each available skill's requirements:

| Gate | Check | Behavior if fails |
|---|---|---|
| `requires.env` | All listed env vars are non-empty | Skill silently excluded |
| `requires.bins` | All listed binaries exist in PATH | Skill silently excluded |
| `requires.skills` | All listed skill dependencies are active | Skill silently excluded |
| `requires.permissions` | Agent's policy includes the permission | Skill silently excluded |
| `enabled` | Skill is not explicitly disabled for this agent | Skill silently excluded |

Silent exclusion is intentional — the agent is never told a skill exists if it cannot use it. This prevents prompt pollution and information leakage.

---

## Catalog Structure (File System)

```
data/
  skills/
    catalog/
      {skillId}/
        {version}/
          SKILL.md
          index.ts          (if executable)
          package.json      (if Node)
          requirements.txt  (if Python)
          catalog-meta.json (catalog metadata)
```

`catalog-meta.json`:
```json
{
  "id": "web-search",
  "name": "web-search",
  "version": "1.2.0",
  "authorAgentId": "JarvisAgent",
  "description": "Searches the web using a configurable search API",
  "tags": ["search", "web", "research"],
  "fileHash": "sha256:abc123...",
  "publishedAt": 1710050000
}
```

---

## Skill Precedence

When multiple skills with the same name are available, precedence is:

1. **Agent workspace** (`groups/{folder}/skills/`) — agent-local override, highest priority
2. **Platform catalog** (`data/skills/catalog/`) — installed skills
3. **Built-in** (`skills/`) — bundled platform skills, lowest priority

An agent's local skill always wins. This allows agents to customize shared skills without affecting others.

---

## Catalog API

### Browse
```
GET /api/skills/catalog
  ?tags=search,web
  ?q=search
  ?page=1&limit=20

Response:
{
  "items": [
    {
      "id": "web-search",
      "name": "web-search",
      "version": "1.2.0",
      "description": "...",
      "tags": ["search", "web"],
      "authorAgentId": "JarvisAgent",
      "installedByAgents": 3,
      "publishedAt": 1710050000
    }
  ],
  "total": 42,
  "page": 1
}
```

### Get Skill Detail
```
GET /api/skills/catalog/{skillId}

Response: full metadata + SKILL.md content + version history
```

### Install Skill to Agent
```
POST /api/skills/catalog/{skillId}/install
{
  "agentId": "SteveJobsAgent",
  "version": "1.2.0"       // optional, defaults to latest
}
```
Copies skill files from catalog to `groups/{agentFolder}/skills/{skillId}/`.

### Publish Skill from Agent
```
POST /api/skills/catalog/publish
{
  "agentId": "JarvisAgent",
  "skillName": "web-search",
  "version": "1.3.0",
  "description": "Updated to use Brave Search API",
  "tags": ["search", "web", "brave"]
}
```
Reads from `groups/{agentFolder}/skills/{skillName}/`, validates, copies to catalog.

### Agent Skill Management
```
GET  /api/agents/{agentId}/skills           → List skills (installed + local + built-in)
POST /api/agents/{agentId}/skills/{skillId}/enable
POST /api/agents/{agentId}/skills/{skillId}/disable
DELETE /api/agents/{agentId}/skills/{skillId}  → Remove installed skill
```

---

## Web UI: Skills Pages

### Catalog Browser (`/skills/catalog`)
- Search bar, tag filter, sort by: newest, most installed, name
- Skill cards: name, description, tags, author agent, install count
- "Install" button → pick target agent → confirm
- Click to open detail view

### Skill Detail View
- Full SKILL.md rendered as markdown
- Requirements: env vars (masked), binaries, dependencies
- Version history: published versions with changelog
- Installed agents: which agents have it installed
- "Install to agent" action
- Raw files view (read-only)

### Agent Skills View (`/agents/{id}/skills`)
- Three sections: Local (workspace-only), Installed (from catalog), Built-in
- Enable/disable toggle per skill
- "Publish to catalog" action for local skills
- "Edit" action opens file editor for local and installed skills
- Gate status: green (active), amber (requirements not met + reason), red (disabled)

### Skill File Editor
- Monaco editor with markdown support for SKILL.md
- File tree for multi-file skills
- Save button → stages change
- "Apply" → writes to disk and triggers skill reload (no agent restart needed)
- Version snapshot created automatically on apply

---

## Skill Reload (Hot Apply)

Skills do not require an agent restart to take effect. The capability prompt is rebuilt at the start of each turn. The reload flow:

1. Skill file written to disk (via editor or file drop)
2. FileSystemWatcher in orchestrator detects change
3. Skill metadata cache invalidated for affected agent(s)
4. Next turn picks up the updated skill definition

This means skill updates are live immediately without disrupting in-flight conversations.

---

## Publishing Guidelines

When publishing a skill to the catalog:

1. **Name must be unique** in the catalog. Publishing a new version of an existing skill increments the version.
2. **Version must follow semver** (1.0.0, 1.2.3, etc.)
3. **Description is required** (min 20 characters)
4. **Tags are recommended** — at least one tag required for catalog discoverability
5. **Executable skills must have an entry point** declared or auto-detected
6. **Environment variable names must be documented** in SKILL.md — agents that install the skill need to know what to configure

These are enforced at publish time by the API. The UI provides inline validation.

---

## Future: External Catalog Sources (Phase C Hook)

The catalog API is designed to support external catalog feeds via a `catalogSource` field on skill entries:

```json
{
  "id": "web-search",
  "catalogSource": "local",   // or "https://external-hub.example.com"
  ...
}
```

External catalog sync (pull from a remote JSON feed, validate, import) is not implemented in the initial release but the schema and API surface are designed to accommodate it without a breaking change.
