# netbot-skills: skill script execution sandbox.
# Pure multi-language execution environment: Python, TypeScript (tsx), C# (dotnet-script).
# No agent framework code, no credentials, no network access by default.
# Skill scripts are volume-mounted at runtime; this image is stable and rarely rebuilt.

FROM mcr.microsoft.com/dotnet/sdk:10.0

RUN apt-get update \
    && apt-get install -y --no-install-recommends \
       python3 python3-pip python3-venv \
       nodejs npm \
       curl ca-certificates \
    && npm install -g tsx \
    && rm -rf /var/lib/apt/lists/*

# Non-root sandbox user.
RUN useradd --create-home --shell /bin/bash skill
USER skill

WORKDIR /workspace
