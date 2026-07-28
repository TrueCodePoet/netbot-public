# netbot Zero Trust Product Architecture

Last Updated: 2026-03-16

## Objective

Define the target zero-trust architecture for netbot as a product that can be deployed independently by individuals, teams, or enterprises.

This document is forward-looking. It describes the security and product goals for:

- remote agents running on different machines
- agent-to-agent communication through a hub API
- external tooling and service integration
- secure credential management
- self-hosted or enterprise-managed deployments that are not tied to a single vendor-operated API hub

The intent is to let customers build secure custom implementations from the netbot base without weakening the core security model.

## Product Direction

netbot should evolve as a deployable control-plane product, not as a single centralized SaaS dependency.

Target product characteristics:

- each customer deployment is an independent trust domain
- a deployment may be personal, team-scoped, or enterprise-scoped
- the control plane may be self-hosted, partner-hosted, or customer-hosted
- remote agents, tools, and channels communicate with the deployment's own hub API
- secure defaults must hold even when customers extend the platform with custom agents, custom tools, and custom policy

This means the security model cannot rely on implicit LAN trust, machine-local trust, or a single globally trusted vendor hub.

## Non-Goals

This document does not assume:

- one shared netbot cloud for every customer
- direct filesystem trust between machines
- long-lived bearer secrets as the only trust model
- unrestricted agent autonomy across trust boundaries

It also does not require immediate adoption of a full SPIFFE/SPIRE stack. The architecture should preserve that option, but the near-term design must remain implementable in netbot's current product shape.

## Core Zero Trust Principles

Every future distributed netbot deployment should follow these principles.

1. Never trust network location.
   A request from the same machine, subnet, VPC, or VPN is not trusted automatically.

2. Authenticate every privileged hop.
   Every agent, operator, automation client, tool broker, and external service integration must present verifiable identity.

3. Authorize every action against policy.
   Identity alone is insufficient. Every privileged operation must be evaluated against policy for the caller, target resource, requested action, and delegation context.

4. Enforce least privilege.
   Agents, tools, and issued credentials must receive only the minimum scope needed for the current action.

5. Preserve delegation chain of custody.
   If one principal acts on behalf of another, the full delegation chain must be tamper-evident and auditable.

6. Prefer short-lived credentials.
   Use expiring tokens, session credentials, and rotating keys rather than long-lived shared secrets.

7. Make each customer deployment sovereign.
   A personal or enterprise deployment must be operable as its own trust domain with its own policy, keys, runtime credentials, and storage.

## Target Deployment Shapes

The product should support all of these without architectural rework.

### 1. Personal Deployment

- one operator
- one hub API
- a small number of local or remote agents
- limited tooling and local secrets

### 2. Team Deployment

- multiple operators
- shared hub API and web client
- remote agents on developer workstations, lab machines, or small servers
- team-scoped tools and channels

### 3. Enterprise Deployment

- multiple operator roles and business units
- multiple remote agents across hosts or clusters
- external tools, data systems, and internal APIs
- enterprise secret stores and identity providers
- deployment-specific compliance, audit, and logging requirements

In all three shapes, the hub remains deployment-local from a trust perspective. A customer can operate one or more hubs, but each hub is its own security boundary.

## Architectural Model

## Control Plane

The hub API remains the authoritative control plane for a deployment.

Responsibilities:

- operator authentication and administration
- agent enrollment and revocation
- policy evaluation or policy orchestration
- runtime configuration distribution
- heartbeat, status, and health aggregation
- task and workflow control
- audit recording
- credential vending or credential-broker integration

The control plane must never require agents to read deployment state directly from SQLite, filesystem paths, or shared folders across machines.

## Agent Plane

Agents are remote control-plane clients.

Responsibilities:

- authenticate to the hub
- fetch configuration snapshots or signed work packages
- execute work under local runtime/tool constraints
- report heartbeats, task progress, and results
- request scoped credentials or delegated access when needed

An agent should be able to run on:

- the same host as the hub
- another machine on the same network
- a cloud VM
- a cluster workload
- a customer-managed environment with custom tools

## Tooling Plane

External tools should not be treated as implicitly trusted extensions of the agent runtime.

Tool access should flow through one of two patterns:

1. Direct tool execution under a local policy sandbox.
2. Brokered access through a credential or capability gateway.

The second pattern is the long-term enterprise model because it allows the product to attenuate privileges per request.

## Principals And Identities

The architecture should distinguish these principal types clearly.

- operator
- hub service
- agent
- delegated sub-agent
- tool broker or credential gateway
- external service principal
- channel integration principal

These identities must remain separate. A runtime session id, machine hostname, channel JID, and agent id are not interchangeable security identifiers.

## Trust Domains

The minimum trust domain should be a single deployment.

Each deployment owns:

- signing keys or trust anchors
- operator auth configuration
- agent enrollment records
- policy configuration
- audit records
- secret-management integration

Future federation between hubs may exist, but it should be explicit and policy-governed. It must not be required for base product operation.

## Remote Agent Communication

Remote agents should communicate with the hub only through authenticated APIs.

Required properties:

- TLS for all remote agent to hub traffic
- agent identity bound to the presented credential
- short-lived access credential or rotating key material
- replay resistance for privileged operations
- policy enforcement per endpoint and per action
- auditable request and delegation identifiers

Minimum initial contract:

- agent enrollment or bootstrap flow
- configuration fetch
- heartbeat
- work claim or work fetch
- result/report upload
- scoped credential request when external access is needed

The current static `X-Netbot-Agent-Key` model is acceptable as a bootstrap stage, but not as the final product contract for multi-machine enterprise deployments.

## Delegation And Inter-Agent Communication

Agent-to-agent communication should be modeled as delegated action, not as unbounded peer trust.

Rules:

- no agent may perform a privileged action without an authenticated caller context
- a sub-agent or downstream agent must receive explicit delegation context
- the effective permissions for a delegated action must be the intersection of:
  - delegator permissions
  - target agent permissions
  - target resource or channel policy
- the delegation chain must be tamper-evident
- maximum delegation depth should be policy-controlled

This is the most important lesson from modern zero-trust agent systems: agents must not become privilege escalators.

## Authorization Model

The product should move toward centralized policy evaluation for privileged operations.

Every decision should consider:

- caller principal
- caller type
- delegator chain
- requested action
- target agent or resource
- target channel or external service
- runtime/tool capability restrictions
- deployment policy

Examples of protected actions:

- spawn or message another agent
- register or mutate a group
- pause, resume, or cancel tasks
- send a cross-channel response
- request external service credentials
- mount tool or workspace resources

The current per-agent configuration model in netbot remains useful, but it should become one input into a larger policy decision rather than the sole enforcement mechanism.

## Credential Strategy

The product should support multiple credential patterns, but prefer short-lived derived credentials over broad static secrets.

### Bootstrap Credentials

Used for:

- first-run operator bootstrap
- initial agent enrollment
- disaster recovery or break-glass administration

Requirements:

- out-of-band distribution
- explicit rotation support
- minimal use after bootstrap

### Session Or Access Tokens

Used for:

- routine operator API access
- remote agent API access
- delegated requests between trusted services

Requirements:

- short TTL
- audience scoping
- revocation or rotation path
- signed claims with issued-at, expiry, and token id

### Derived Tool Credentials

Used for:

- cloud storage access
- GitHub or Git provider access
- database connections
- internal API calls
- MCP or tool-server access

Requirements:

- generated on demand
- scoped to the effective permission set
- time-bounded
- auditable back to the requesting principal and delegation chain

## Credential Broker / Gateway

Enterprise deployments will need a broker pattern for external tooling.

The product should support a credential gateway that:

- authenticates the calling agent or service
- validates delegation context
- evaluates policy for a target service and action
- issues or retrieves scoped credentials
- logs the request, decision, and expiry

Examples:

- AWS STS session credentials scoped to allowed buckets or prefixes
- GitHub App installation tokens scoped to repositories and operations
- database credentials scoped to a schema or role
- temporary certificates for internal service calls
- presigned URLs or signed requests for bounded object access

The platform should treat this gateway as a policy enforcement point, not just a convenience wrapper.

## External Tooling Model

Custom deployments will want to add their own tools. The base product should allow this safely.

Required product properties:

- tool manifests must declare required permissions and target systems
- tool execution policy must be centrally configurable per deployment
- tool calls should be attributable to a principal and task
- tools with external side effects should support approval, policy checks, or both
- secrets required by tools should be provided by the broker or secret store, not embedded in tool definitions

For enterprise use, the product should distinguish between:

- local sandboxed tools
- hub-approved remote tool endpoints
- customer-provided enterprise tool connectors

## Secret Management

The base product must not depend on one secret backend, but it must integrate cleanly with several.

Required integration points:

- environment-variable secrets for simple deployments
- mounted secret files for container deployments
- cloud secret managers
- Vault or OpenBao style secret backends
- enterprise identity systems capable of vending short-lived secrets

Product rule:

- the hub should reference secret sources and secret policies
- the hub should avoid persisting raw long-lived secrets in SQLite wherever possible
- agents should receive secret material only when required and only in the narrowest usable scope

## Audit And Observability

A product-grade zero-trust deployment must produce usable audit records.

Every privileged operation should emit:

- request id
- principal id
- principal type
- delegator chain
- target resource
- requested action
- allow or deny decision
- policy reason
- credential issuance metadata when applicable
- timestamps and expiration data

The product should support forwarding this data to deployment-local logging and SIEM systems.

Distributed tracing is desirable for enterprise environments, but the minimum requirement is durable, queryable audit evidence.

## Product Extensibility Rules

To let developers and owners build secure custom implementations from the base product, these boundaries should remain stable.

### Stable Extension Surfaces

- hub API contracts
- agent capability declarations
- tool manifest schema
- policy input and decision schema
- credential broker plugin interface
- audit event schema

### Unsafe Extension Patterns To Avoid

- direct agent reads of control-plane storage
- shared static admin or tool tokens across agents
- custom tools that bypass hub policy enforcement entirely
- unsigned cross-agent control messages
- deployment logic that assumes all agents run on the same host

## Phased Implementation Goals

## Phase 1: Secure Product Baseline

- authenticated operator API
- authenticated agent API
- per-agent capability restrictions
- deployment-local secret configuration
- auditable heartbeats and control-plane mutations

## Phase 2: Signed Internal Control Messages

- signed IPC or work envelopes
- nonce or message-id replay protection
- TTL on privileged internal commands
- central authorization for task mutation and agent control

## Phase 3: Remote Agent Trust Upgrade

- remote agent enrollment flow
- rotating or short-lived agent credentials
- audience-scoped hub tokens
- signed work claims and result submission

## Phase 4: Delegation-Aware Authorization

- explicit delegation context on agent-to-agent calls
- permission intersection for delegated actions
- delegation depth controls
- policy tests for allow and deny paths

## Phase 5: Credential Gateway

- pluggable credential broker interface
- first service-specific implementation for a high-value external target
- short-lived derived credentials with audit metadata
- broker policy inputs aligned with delegation model

## Phase 6: Enterprise Trust Integration

- external IdP integration
- advanced policy backends if needed
- stronger workload identity options for cluster deployments
- deployment-specific compliance, audit, and retention controls

## Recommended Near-Term Design Decisions

1. Treat every deployment as an independent trust domain.
2. Keep hub APIs as the only remote control path for agents.
3. Replace unsigned privileged IPC with signed envelopes.
4. Add a policy decision layer before expanding remote agent features.
5. Design external tooling around scoped, expiring credentials.
6. Keep secret-store integration pluggable and deployment-neutral.
7. Preserve the option to add stronger workload identity later without making it mandatory now.

## Summary

The target netbot product should support personal and enterprise deployments with the same core zero-trust model:

- independent deployment-local hubs
- authenticated and authorized remote agents
- explicit delegation and chain of custody
- least-privilege external tooling
- brokered credential management
- extensible policy and audit surfaces

That is the right foundation for secure custom implementations built from the netbot base, whether the customer is one individual on one machine or an enterprise operating many remote agents across multiple environments.