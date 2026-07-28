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

COPY package.json ./
RUN npm install --omit=dev

COPY --from=build /app/dist ./dist

ENV NETBOT_IPC_INBOUND=/ipc/inbound
ENV NETBOT_IPC_OUTBOUND=/ipc/outbound
ENV NETBOT_IPC_STATUS=/ipc/status
ENV NETBOT_CHANNEL_ID=webhook-ts
EXPOSE 3979

CMD ["node", "dist/index.js"]
