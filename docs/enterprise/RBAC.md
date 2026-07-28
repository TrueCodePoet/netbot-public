# Netbot Enterprise — RBAC Specification

## Role Model

Roles and permissions are **fully DB-driven** — no hardcoded enums in middleware. The five built-in roles below are seed data inserted on first migration. They are protected (cannot be deleted) but can be cloned to create custom roles.

**Custom roles** are created by a SuperAdmin via the web UI or API. A custom role is a named set of `(resource, action)` permission pairs drawn from the same pool as the built-in roles. There is no hierarchy or inheritance between roles — each role's permissions are explicit.

The `RequirePermission(resource, action)` middleware queries the cached permission table on every request. The cache is refreshed every 60 seconds.

---

## Built-in Roles (Seed Data)

### SuperAdmin
Full platform access. There must always be at least one SuperAdmin.
- Manage all agents, channels, skills, tasks, sessions
- Manage RBAC: create/edit/delete users and roles
- View and export audit logs
- Rotate bootstrap and API tokens
- Register and remove remote agent nodes
- Access all settings

### Operator
Full operational access. Cannot manage RBAC or system-level security settings.
- Manage all agents, channels, skills, tasks, sessions
- Start/stop/restart agents and channels
- View audit logs (read-only)
- Cannot create users or modify roles

### Developer
Scoped to assigned agents. Cannot touch channels, RBAC, or other agents' config.
- Read/write agent workspace files (SOUL.md, skills, memory)
- Update agent runtime config (engine, model, thinking)
- View agent sessions and logs
- Install skills from catalog
- Publish skills to catalog
- Cannot restart processes, modify channel endpoints, or view other agents' data

### Viewer
Read-only access across assigned scope. Suitable for monitoring dashboards.
- View agents, channels, sessions, tasks, skills
- View audit log (read-only)
- Cannot modify anything

### AgentKey
Machine identity. Used by agents and remote nodes to call the API.
- Call `/agent-api/*` endpoints only
- Scoped to a single agent or node
- Cannot access management endpoints
- Issued programmatically, not through UI login

---

## Permission Matrix

| Resource | Action | SuperAdmin | Operator | Developer | Viewer | AgentKey |
|---|---|---|---|---|---|---|
| **Agents** | read | ✓ | ✓ | ✓ (scoped) | ✓ (scoped) | ✓ (own) |
| | write | ✓ | ✓ | ✓ (scoped) | — | — |
| | restart | ✓ | ✓ | — | — | — |
| | delete | ✓ | ✓ | — | — | — |
| **Agent Files** | read | ✓ | ✓ | ✓ (scoped) | ✓ (scoped) | — |
| | write | ✓ | ✓ | ✓ (scoped) | — | — |
| **Channels** | read | ✓ | ✓ | — | ✓ | — |
| | write | ✓ | ✓ | — | — | — |
| | restart | ✓ | ✓ | — | — | — |
| | delete | ✓ | ✓ | — | — | — |
| **Route Bindings** | read | ✓ | ✓ | — | ✓ | — |
| | write | ✓ | ✓ | — | — | — |
| **Sessions** | read | ✓ | ✓ | ✓ (scoped) | ✓ (scoped) | ✓ (own) |
| | reset | ✓ | ✓ | ✓ (scoped) | — | — |
| **Tasks** | read | ✓ | ✓ | ✓ (scoped) | ✓ (scoped) | ✓ (own) |
| | write | ✓ | ✓ | ✓ (scoped) | — | ✓ (own) |
| | cancel | ✓ | ✓ | ✓ (scoped) | — | ✓ (own) |
| **Skills (agent)** | read | ✓ | ✓ | ✓ (scoped) | ✓ (scoped) | — |
| | install | ✓ | ✓ | ✓ (scoped) | — | — |
| | publish | ✓ | ✓ | ✓ (scoped) | — | — |
| **Skill Catalog** | read | ✓ | ✓ | ✓ | ✓ | — |
| | write | ✓ | ✓ | — | — | — |
| **Remote Nodes** | read | ✓ | ✓ | — | ✓ | — |
| | register | ✓ | ✓ | — | — | — |
| | remove | ✓ | ✓ | — | — | — |
| **Users** | read | ✓ | — | — | — | — |
| | write | ✓ | — | — | — | — |
| **Roles** | read | ✓ | — | — | — | — |
| | write | ✓ | — | — | — | — |
| **Audit Log** | read | ✓ | ✓ | — | — | — |
| | export | ✓ | — | — | — | — |
| **Settings** | read | ✓ | ✓ | — | — | — |
| | write | ✓ | — | — | — | — |
| **API Tokens** | rotate | ✓ | ✓ (own) | ✓ (own) | ✓ (own) | — |

---

## Custom Roles

Any SuperAdmin can create a custom role:

```
POST /api/roles
{
  "name": "channel-admin",
  "description": "Can manage channels but not agents"
}

PUT /api/roles/channel-admin/permissions
{
  "permissions": [
    { "resource": "channels", "action": "read" },
    { "resource": "channels", "action": "write" },
    { "resource": "channels", "action": "restart" }
  ]
}
```

**Constraints:**
- Custom role names must be unique across built-in + custom roles
- A custom role can be deleted only if no users are currently assigned to it (returns 409 if violated)
- Built-in roles (SuperAdmin/Operator/Developer/Viewer/AgentKey) cannot be deleted or have their permissions modified
- Built-in roles can be cloned: `POST /api/roles?cloneFrom=operator` creates an editable copy

---

## User Model

```json
{
  "id": "usr_abc123",
  "displayName": "Alice",
  "email": "alice@example.com",
  "roleId": "operator",             // built-in or custom role ID
  "scopedAgentIds": [],             // empty = all agents the role permits
  "apiKeyHash": "...",
  "ssoProvider": "oidc",            // null for local-only users
  "ssoSubjectId": "sub_xyz",        // OIDC sub claim
  "createdAt": 1710000000,
  "lastSeenAt": 1710050000,
  "active": true
}
```

**Scoped agents**: Developers and Viewers can be restricted to a subset of agents. `scopedAgentIds: []` means "all agents the role permits".

---

## API Authorization

Every API endpoint checks:
1. JWT is valid and not expired
2. Actor's role has the required `(resource, action)` permission
3. If actor has `scopedAgentIds`, the target resource is within scope

### Middleware: `RequirePermission(resource, action)`

```csharp
[RequirePermission("agents", "write")]
[HttpPost("/api/agents/{agentId}/config")]
public async Task<IActionResult> UpdateAgentConfig(...)
```

The middleware:
1. Extracts actor from JWT claims
2. Looks up role from in-memory cache (refreshed every 60s from DB)
3. Checks permission matrix
4. Checks scope if `scopedAgentIds` is set on the user
5. Returns 403 with structured error if denied
6. Appends actor identity to `HttpContext.Items` for audit logging

### Structured 403 Response

```json
{
  "error": "forbidden",
  "required": { "resource": "agents", "action": "write" },
  "actorRole": "viewer"
}
```

---

## Audit Log

Every mutating API call automatically records:

```json
{
  "id": 1234,
  "actorId": "usr_abc123",
  "actorDisplayName": "Alice",
  "action": "agent.config.update",
  "resourceType": "agent",
  "resourceId": "JarvisAgent",
  "beforeJson": "{ \"engine\": \"copilot-sdk\", \"model\": \"gpt-4\" }",
  "afterJson": "{ \"engine\": \"claude-cli\", \"model\": \"claude-opus-4-1\" }",
  "ipAddress": "192.168.1.10",
  "createdAt": 1710050000
}
```

### Action Naming Convention
`{resourceType}.{subResource?}.{verb}`

Examples:
- `agent.config.update`
- `agent.file.write`
- `agent.restart`
- `channel.endpoint.create`
- `channel.endpoint.delete`
- `skill.catalog.publish`
- `user.create`
- `user.role.change`
- `rbac.permission.grant`
- `session.reset`
- `task.cancel`

### Retention
- Default: 90 days
- Configurable via `NETBOT_AUDIT_RETENTION_DAYS`
- SuperAdmin can export to JSON/CSV

---

## Authentication Flows

### Browser Login (Web UI)
1. User visits `/login`
2. Enters API key (generated at account creation)
3. Server exchanges API key for short-lived JWT (1h) + refresh token (7d)
4. JWT stored in secure HttpOnly cookie
5. Refresh handled automatically by Blazor service

### API Client (CLI / External)
1. Client sends `Authorization: Bearer {jwt}` header
2. JWT issued via `POST /api/auth/token` with API key in body
3. No refresh flow for API clients — re-issue as needed

### Remote Node Registration
1. Node is provisioned with a one-time `registrationToken` by a SuperAdmin or Operator
2. Node calls `POST /agent-api/nodes/register` with the token
3. Control plane validates token (single-use, 24h expiry), returns `nodeToken` (JWT)
4. Node uses `nodeToken` for all subsequent agent-api calls
5. `nodeToken` auto-refreshed via heartbeat endpoint

### AgentKey (Bot Container)
1. Issued by the orchestrator at container launch time
2. Scoped to a single agent, single turn
3. Short TTL (15 minutes)
4. Used only for `/agent-api/agents/{agentId}/*` endpoints

---

## API Key Management

- API keys are generated as `nb_{random_256bit_hex}`
- Only the SHA-256 hash is stored in the database
- Keys are shown exactly once at creation (user must copy)
- Rotation: new key generated, old key immediately invalidated
- SuperAdmin can invalidate any user's key
- Users can rotate their own key

---

## SSO / Identity Providers

Authentication is handled by pluggable `IIdentityProvider` implementations.

### Providers

| Provider | Status | Config |
|---|---|---|
| Local API Key | Phase 0 (built-in) | Always available |
| OIDC / OAuth2 | Phase 1 | `NETBOT_OIDC_AUTHORITY`, `NETBOT_OIDC_CLIENT_ID`, `NETBOT_OIDC_CLIENT_SECRET` |
| SAML | Future | `IIdentityProvider` plug-in |
| LDAP / Active Directory | Future | `IIdentityProvider` plug-in |

### OIDC Flow

1. Login page shows "Sign in with {provider}" button when OIDC is configured
2. Redirect to OIDC authority → user authenticates → callback to `/api/auth/oidc/callback`
3. On first SSO login: local user record created with `ssoProvider` + `ssoSubjectId`, assigned default role (`Viewer`) unless claim mapping overrides
4. On subsequent logins: existing user record found by `ssoSubjectId`, session issued
5. SSO users can also have a local API key for CLI/script use

### Role Claim Mapping

Map an OIDC claim to a netbot role. Set `NETBOT_OIDC_ROLE_CLAIM=groups` and `NETBOT_OIDC_ROLE_MAP=engineers:operator,admins:superadmin`.

If the user's OIDC claim contains a mapped value, that role is assigned on login. If the claim is absent or unmapped, the default role (`Viewer`) is used.

### `GET /api/auth/providers`

Returns the list of available auth providers — used by the login page to conditionally show SSO buttons:

```json
{
  "providers": [
    { "id": "local", "displayName": "API Key", "enabled": true },
    { "id": "oidc", "displayName": "Sign in with Okta", "enabled": true, "authUrl": "/api/auth/oidc/start" }
  ]
}
```

---

## First-Run Bootstrap

On first startup with no users in the database:
1. Platform generates a one-time `installToken` (logged to console / written to `build/install-token.txt`)
2. Operator visits `/setup` in the browser
3. Enters `installToken` to create the first SuperAdmin account
4. `installToken` is invalidated after use
5. From here, SuperAdmin can create additional users via the web UI

This replaces the current `NETBOT_CONTROL_BOOTSTRAP_TOKEN` approach for enterprise deployments (the existing bootstrap token remains as a fallback for headless/script-driven setups).
