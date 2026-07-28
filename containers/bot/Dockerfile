# Build the direct in-container bot runtime as a self-contained binary.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS agent-runtime-build

WORKDIR /src
COPY containers/bot/agent-runtime/ ./agent-runtime/
COPY src/netbot.Core/ ./netbot.Core/
RUN dotnet publish ./agent-runtime/Netbot.BotRuntime.csproj -c Release -o /out/agent-runtime

# netbot-bot: agent execution container.
# Runs inside the container isolation layer on behalf of a single group turn.
# The host mounts the group folder and data/ipc paths; this image provides the
# language runtimes the agent needs (Node/tsx, Python, dotnet-script).
# Keep this image SMALL — it is pulled/cached per deploy, not per turn.

FROM node:22-bookworm-slim

RUN apt-get update \
    && apt-get install -y --no-install-recommends \
       python3 python3-pip python3-venv \
       curl ca-certificates gnupg \
    && npm install -g tsx @github/copilot \
    && rm -rf /var/lib/apt/lists/*

# Docker CLI only (not the daemon) — for DinD sub-agent spawning.
RUN curl -fsSL https://download.docker.com/linux/debian/gpg | gpg --dearmor -o /usr/share/keyrings/docker.gpg \
    && echo "deb [arch=$(dpkg --print-architecture) signed-by=/usr/share/keyrings/docker.gpg] \
       https://download.docker.com/linux/debian bookworm stable" > /etc/apt/sources.list.d/docker.list \
    && apt-get update \
    && apt-get install -y --no-install-recommends docker-ce-cli \
    && rm -rf /var/lib/apt/lists/*

# Non-root user — agent code should not run as root.
RUN useradd --create-home --shell /bin/bash agent

# Agent runner — executed for each turn when running in bot-container mode (§10).
COPY --chown=agent:agent containers/bot/agent-runner/ /agent-runner/

# Direct in-container runtime (Phase B).
COPY --from=agent-runtime-build /out/agent-runtime/ /agent-runtime/
COPY containers/bot/agent-runtime/js/package.json /agent-runtime/js/package.json
RUN cd /agent-runtime/js && npm install --omit=dev
COPY --chown=agent:agent containers/bot/agent-runtime/js/ /agent-runtime/js/
RUN chmod +x /agent-runtime/netbot-bot-runtime

# Runtime tool source catalog.
# The host mounts a filtered /agent-tools/ view per agent, while the full catalog
# stays available internally at /opt/netbot-agent-tools-all/.
COPY --chown=agent:agent containers/bot/mcp-tools/ /opt/netbot-agent-tools-all/

USER agent

WORKDIR /workspace
