# netbot Control Plane Architecture

Last Updated: 2026-03-12

## Objective

Build netbot as a small, secure control plane with multiple clients.

Near-term goals:

- preserve the existing netbot runtime host and Copilot-backed bot-container bridge
- add a dedicated HTTP API for control-plane operations
- add a server-side Blazor .NET 10 web client as the first API consumer
- keep the design stateless at the UI layer so the web surface can run in a container today and move into a Linux cluster later

This document intentionally treats netbot as the active product. netClaw is not the target architecture.

## Target Shape

The control plane should be split into three delivery surfaces:

1. `netbot.App`
   - long-running runtime host and operator CLI
   - owns orchestration, channels, scheduler, IPC watcher, runtime bridge, and state mutation side effects

2. `netbot.Api`
   - ASP.NET Core Web API over the runtime host's control-plane state
   - exposes authenticated endpoints for agents, sessions, tasks, channels, runtime, and health
   - becomes the integration seam for all remote or GUI clients

3. `netbot.Web`
   - server-side Blazor .NET 10 web client
   - consumes `netbot.Api`
   - does not read SQLite or runtime folders directly

## Deployment Model

The first deployment can still be single-node:

- one stateful netbot runtime host
- one API process
- one Blazor web process

All three can run together in Docker Compose for demo use.

Longer term, only the runtime host is inherently stateful. The API and web layers should be designed to run separately and scale horizontally behind a reverse proxy.

That means:

- SQLite, sessions, channel processes, IPC directories, and runtime containers stay attached to the runtime host node
- API and Web are designed to be stateless clients over the runtime host's stateful services
- if netbot later moves into Proxmox or a Linux cluster, the web app can move first without redesigning the control plane

## Why API-First

An API-first control plane is the safest way to avoid painting the project into a corner.

Benefits:

- multiple clients can share one authoritative control surface
- the Blazor web app remains a client, not a second backend
- auth and auditing can be centralized in one place
- the web app can be containerized independently from runtime execution
- future clients such as mobile admin tools, desktop control apps, or automation integrations can reuse the same API

## Security Principles

The control plane must be simple and effective.

Security requirements:

- all mutating API operations require authentication
- all control-plane reads except liveness probes require authentication
- no browser or client reads SQLite or filesystem state directly
- all secrets remain in environment variables or secure configuration sources
- all control-plane traffic is expected to run over HTTPS in remote deployments
- the system remains safe by default when bound to loopback locally

## Authentication Model

JWT bearer tokens are the right long-term fit for netbot's control plane, but they should be introduced in a simple way.

Recommended model:

1. Bootstrap admin token
   - configured out of band through environment or secret storage
   - used only to obtain or rotate access credentials
   - never used directly for routine API access

2. Short-lived JWT access tokens
   - signed by the API using a strong operator-provided signing key
   - include minimal claims: subject, role, issued time, expiry, token id
   - default expiry should stay short, for example 15 minutes

3. Refresh or re-login strategy
   - can be added after the initial secure baseline
   - not required for the first demo if the operator re-authenticates explicitly

4. Blazor web client
   - authenticates against the API
   - stores its own authenticated session using secure server-side mechanisms
   - should never embed bootstrap secrets in page markup or client-visible JavaScript

Why JWT instead of a static shared bearer token for everything:

- better separation between bootstrap secret and everyday access
- expiry reduces blast radius if an access token leaks
- future multi-client and cluster scenarios become easier
- ecosystem support in ASP.NET Core is mature and well understood

Why not start with username/password auth:

- it adds user lifecycle, password hashing, reset flows, and storage before the product actually needs multi-user accounts
- operator-controlled bootstrap plus JWT is simpler for a self-hosted v1 control plane

## First Run

The first-run story needs to stay simple.

Current baseline:

- the API starts only when `NETBOT_CONTROL_BOOTSTRAP_TOKEN` and `NETBOT_CONTROL_JWT_SIGNING_KEY` are provided
- the effective operator identity is a single logical admin subject: `netbot-operator`
- persistence today is secret persistence, not account persistence: the bootstrap token and signing key live in environment variables or deployment secret storage

Implemented setup flow:

1. installer starts the API with an install bootstrap token and JWT signing key in deployment secrets
2. first-run client calls `GET /api/setup/status`
3. if bootstrap is needed, first-run client calls `POST /api/setup/bootstrap-admin` with the install token and a real operator bootstrap token
4. the API persists the admin record in SQLite with a hashed bootstrap token
5. routine operator login then uses `POST /api/auth/token` against the persisted admin bootstrap token

Recommended first-run flow:

1. installer or compose file generates a strong bootstrap token and a strong JWT signing key
2. those secrets are persisted in the host's secret store or deployment environment, not in browser storage
3. the operator uses the bootstrap token once to mint a short-lived JWT
4. the web app or operator client reuses JWTs for normal control-plane access

That is enough for the first secure slice, but it is not yet a persisted multi-user account system.

Recommended next step after the first slice:

- add a local-only bootstrap command that creates a persisted admin record in netbot's store
- store only token hashes or bootstrap material metadata in the database
- keep the JWT signing key in deployment secrets, not in SQLite

That gives netbot a real persisted administrator profile without taking on full username/password account management.

## Agent Identity And Hub Routing

End agents should be treated as control-plane clients of the hub.

Rules:

- every agent has a stable hub identity
- external channels never talk to SQLite or runtime folders directly
- all remote control traffic goes through the central API
- agents fetch configuration snapshots from the hub instead of reading local config files ad hoc

Near-term identity model:

- every registered group now has a persisted `agentId`
- root agents default to a stable folder-based `agentId`
- sub-agents persist their own explicit `agentId`
- runtime session ids are separate from agent identities and can change over time

Longer-term contract:

- keep session ids, channel ids, and agent ids distinct
- route agent heartbeats, status, and configuration pull requests through the hub API only

This separation matters because session ids are ephemeral runtime state, while agent ids must remain stable for management, auditing, and configuration.

## Agent Hub Endpoints

The first agent-facing hub contract is now:

- admin issues an agent access key through `POST /api/agents/{agentId}/access-key`
- agent fetches config through `GET /agent-api/agents/{agentId}/config` with `X-Netbot-Agent-Key`
- agent reports health through `POST /agent-api/agents/{agentId}/heartbeat` with `X-Netbot-Agent-Key`

This keeps always-live agents behind the hub API instead of letting them read local state directly.

## Authorization Model

Authorization should start very small:

- one `admin` role for the initial control plane
- all authenticated users are operators
- future roles can be added later if netbot becomes multi-user

Initial authorization split:

- anonymous:
  - `GET /healthz`
- authenticated admin:
  - all `/api/*` endpoints

## API Design Rules

The API must expose control-plane operations, not raw database tables.

Good examples:

- `POST /api/auth/token`
- `GET /api/agents`
- `GET /api/agents/{id}`
- `GET /api/sessions`
- `POST /api/sessions/{groupFolder}/reset`
- `GET /api/tasks`
- `POST /api/tasks/{id}/pause`
- `GET /api/channels`
- `GET /api/runtime`
- `GET /api/health`

Bad examples:

- raw SQL-style CRUD over every table
- direct filesystem path browsing endpoints
- endpoints that reveal secret values or token material

## Secure-by-Default Hosting

For the initial API and web rollout:

- default bind should be loopback unless explicitly configured otherwise
- the API should refuse insecure auth configuration at startup
- production remote access should assume TLS termination through a reverse proxy or ingress
- logs must not print raw bearer tokens, bootstrap tokens, or signing keys

Suggested environment variables:

- `NETBOT_CONTROL_BIND`
- `NETBOT_CONTROL_PORT`
- `NETBOT_CONTROL_BOOTSTRAP_TOKEN`
- `NETBOT_CONTROL_JWT_SIGNING_KEY`
- `NETBOT_CONTROL_TOKEN_ISSUER`
- `NETBOT_CONTROL_TOKEN_AUDIENCE`

## Demo-First Scope

The first implementation slice should not attempt a full distributed platform.

It should do these four things well:

1. create a dedicated authenticated API project
2. expose read-only operator views for agents, sessions, tasks, channels, runtime, and health
3. create a Blazor Server web client that consumes those endpoints
4. keep both API and Web container-ready from the start

## Future-Proofing Constraints

To preserve future Copilot/Claude runtime parity without implementing it now:

- keep runtime DTOs engine-neutral
- keep capability reporting adapter-driven
- do not encode Copilot-only assumptions into control-plane contract names
- keep session and runtime inspection surfaces generic enough to support another engine later

## Non-Goals Right Now

These are explicitly not required for the first secure control-plane slice:

- multi-user RBAC
- external identity providers
- refresh-token persistence
- clustered runtime execution
- distributed database replacement for SQLite

Those can come later if the deployment model demands them.