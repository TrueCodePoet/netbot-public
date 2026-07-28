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

# Baileys needs python3/make/g++ for native addons (libsignal)
RUN apk add --no-cache python3 make g++

COPY package.json ./
RUN npm install --omit=dev

COPY --from=build /app/dist ./dist

# IPC directories are bind-mounted at runtime by ChannelServiceManager.
ENV NETBOT_IPC_INBOUND=/ipc/inbound
ENV NETBOT_IPC_OUTBOUND=/ipc/outbound
ENV NETBOT_IPC_STATUS=/ipc/status
ENV NETBOT_CHANNEL_ID=whatsapp-ts
# Auth state directory — bind-mounted from host so sessions survive restarts
ENV WHATSAPP_AUTH_DIR=/ipc/auth

CMD ["node", "dist/index.js"]
