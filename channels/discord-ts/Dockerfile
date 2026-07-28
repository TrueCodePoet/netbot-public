# ── Build stage ──────────────────────────────────────────────────────────────
FROM node:22-alpine AS build
WORKDIR /app

COPY package.json ./
RUN npm install

COPY tsconfig.json ./
COPY src ./src
RUN npx tsc

# ── Runtime stage ─────────────────────────────────────────────────────────────
FROM node:22-alpine
WORKDIR /app

# ffmpeg for @discordjs/voice audio processing
RUN apk add --no-cache ffmpeg python3 make g++

COPY package.json ./
RUN npm install --omit=dev

COPY --from=build /app/dist ./dist

# IPC directories are bind-mounted at runtime by ChannelServiceManager.
# These ENV stubs are overridden by the -e flags passed to docker run.
ENV NETBOT_IPC_INBOUND=/ipc/inbound
ENV NETBOT_IPC_OUTBOUND=/ipc/outbound
ENV NETBOT_IPC_STATUS=/ipc/status
ENV NETBOT_CHANNEL_ID=discord-ts

CMD ["node", "dist/index.js"]
