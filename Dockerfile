# ── Stage 1: build ──────────────────────────────────────────────────────────────
# Full SDK to compile and publish a self-contained linux-x64 binary.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

WORKDIR /src
COPY . .

RUN dotnet publish src/netbot.App/netbot.App.csproj \
    -c Release \
    -r linux-x64 \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:PublishTrimmed=false \
    -o /publish

# Write the version: prefer VERSION build-arg, else date-based fallback.
ARG VERSION=""
RUN if [ -n "$VERSION" ]; then \
      echo "$VERSION" > /publish/version.txt; \
    else \
      echo "$(date +%Y.%m.%d)-dev" > /publish/version.txt; \
    fi

# ── Stage 2: runtime ────────────────────────────────────────────────────────────
# runtime-deps only — no SDK, no compiler. ~200 MB vs ~1 GB for the full SDK image.
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0

# Non-root user for security hardening (mirrors OpenClaw's USER node pattern).
RUN useradd --create-home --shell /bin/false netbot

WORKDIR /opt/netbot

# Binary + version tag
COPY --from=build /publish ./

# Container image recipes needed at runtime for DinD agent spawning.
COPY containers/ /opt/netbot/containers/

# Data directory — always a volume in production so it survives redeploys.
RUN mkdir -p /data && chown netbot:netbot /data
VOLUME ["/data"]

USER netbot

# NETBOT_DATA_DIR tells the binary where the data volume is mounted.
# NETBOT_GATEWAY_PORT is the HTTP health/status listener.
ENV NETBOT_DATA_DIR=/data \
    NETBOT_GATEWAY_PORT=5057 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1

EXPOSE 5057

ENTRYPOINT ["/opt/netbot/netbot"]
CMD ["run"]
