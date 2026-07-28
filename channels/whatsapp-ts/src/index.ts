import makeWASocket, {
  DisconnectReason,
  useMultiFileAuthState,
  fetchLatestBaileysVersion,
  makeCacheableSignalKeyStore,
  type WASocket,
  type proto,
} from "@whiskeysockets/baileys";
import { Boom } from "@hapi/boom";
import pino from "pino";
import crypto from "crypto";
import {
  type ChannelInboundMessage,
  type ChannelOutboundMessage,
  type ChannelStatusReport,
  dmJid,
  groupJid,
  parseJid,
} from "./types.js";
import {
  writeInboundMessage,
  startOutboundPoller,
  startStatusReporter,
  stopStatusReporter,
} from "./ipc.js";

// ─── Config ───────────────────────────────────────────────────────────────────

const AUTH_DIR = process.env.WHATSAPP_AUTH_DIR ?? "/ipc/auth";
const TRIGGER_PATTERN = process.env.WHATSAPP_TRIGGER_PATTERN ?? null;
const IPC_POLL_INTERVAL_MS = parseInt(process.env.IPC_POLL_INTERVAL_MS ?? "150", 10);
const STATUS_INTERVAL_MS = parseInt(process.env.STATUS_INTERVAL_MS ?? "30000", 10);
const CHANNEL_ID = process.env.NETBOT_CHANNEL_ID ?? "whatsapp-ts";

// Silent pino logger — Baileys logs noise; use BAILEYS_LOG_LEVEL=debug to enable
const logger = pino({ level: process.env.BAILEYS_LOG_LEVEL ?? "silent" });

// ─── State ────────────────────────────────────────────────────────────────────

let connectionState: ChannelStatusReport["state"] = "starting";
let stateChangedAt = new Date().toISOString();
let lastMessageAt: string | null = null;
let errorCount = 0;
let lastError: string | null = null;
let sock: WASocket | null = null;

function setState(s: ChannelStatusReport["state"], detail?: string): void {
  connectionState = s;
  stateChangedAt = new Date().toISOString();
  if (detail) lastError = detail;
  console.log(`[whatsapp-ts] state → ${s}${detail ? `: ${detail}` : ""}`);
}

// ─── Message body extraction ──────────────────────────────────────────────────

function extractBody(msg: proto.IWebMessageInfo): string | null {
  const m = msg.message;
  if (!m) return null;
  return (
    m.conversation ??
    m.extendedTextMessage?.text ??
    m.imageMessage?.caption ??
    m.videoMessage?.caption ??
    m.buttonsResponseMessage?.selectedDisplayText ??
    m.listResponseMessage?.title ??
    null
  ) as string | null;
}

// ─── Connection ───────────────────────────────────────────────────────────────

async function connectToWhatsApp(): Promise<void> {
  const { state, saveCreds } = await useMultiFileAuthState(AUTH_DIR);
  const { version } = await fetchLatestBaileysVersion();

  sock = makeWASocket({
    version,
    auth: {
      creds: state.creds,
      keys: makeCacheableSignalKeyStore(state.keys, logger),
    },
    // Prints QR as ASCII art; requires no extra package
    printQRInTerminal: true,
    logger,
  });

  sock.ev.on("connection.update", (update) => {
    const { connection, lastDisconnect, qr } = update;

    if (qr) {
      setState("starting", "scan QR code in WhatsApp app → Linked Devices → Link a Device");
    }

    if (connection === "open") {
      setState("connected");
      console.log("[whatsapp-ts] Connected to WhatsApp");
    }

    if (connection === "close") {
      const statusCode = (lastDisconnect?.error as Boom)?.output?.statusCode;
      const shouldReconnect = statusCode !== DisconnectReason.loggedOut;
      if (shouldReconnect) {
        const reason = DisconnectReason[statusCode as keyof typeof DisconnectReason] ?? statusCode;
        setState("reconnecting", `closed (${reason})`);
        errorCount++;
        void connectToWhatsApp();
      } else {
        setState("failed", "logged out — delete auth dir and restart to re-pair");
        console.error("[whatsapp-ts] Logged out. Delete the auth directory and restart to scan QR again.");
      }
    }
  });

  sock.ev.on("creds.update", saveCreds);

  sock.ev.on("messages.upsert", ({ messages, type }) => {
    if (type !== "notify") return;

    for (const msg of messages) {
      if (msg.key.fromMe) return;
      if (!msg.message) return;

      const body = extractBody(msg);
      if (!body) return;

      const waRemoteJid = msg.key.remoteJid ?? "";
      const isGroup = waRemoteJid.endsWith("@g.us");

      // In groups, optionally gate on TRIGGER_PATTERN
      if (isGroup && TRIGGER_PATTERN && !new RegExp(TRIGGER_PATTERN, "i").test(body)) {
        return;
      }

      const chatJid = isGroup ? groupJid(waRemoteJid) : dmJid(waRemoteJid);
      const senderWaJid = isGroup ? (msg.key.participant ?? waRemoteJid) : waRemoteJid;

      const inbound: ChannelInboundMessage = {
        protocol: "1",
        type: "message",
        id: msg.key.id ?? crypto.randomUUID(),
        channelId: CHANNEL_ID,
        chatJid,
        sender: senderWaJid.split("@")[0],
        senderName: msg.pushName ?? senderWaJid.split("@")[0],
        body,
        timestamp: new Date(Number(msg.messageTimestamp) * 1000).toISOString(),
        isGroup,
        mediaType: null,
        mediaRef: null,
      };

      try {
        writeInboundMessage(inbound);
        lastMessageAt = new Date().toISOString();
      } catch (err) {
        console.error("[whatsapp-ts] Failed to write inbound:", err);
        errorCount++;
        lastError = String(err);
      }
    }
  });
}

// ─── Outbound IPC handler ─────────────────────────────────────────────────────

function splitMessage(text: string, limit: number): string[] {
  if (text.length <= limit) return [text];
  const chunks: string[] = [];
  let remaining = text;
  while (remaining.length > 0) {
    if (remaining.length <= limit) { chunks.push(remaining); break; }
    let split = remaining.lastIndexOf("\n", limit);
    if (split <= 0) split = limit;
    chunks.push(remaining.slice(0, split));
    remaining = remaining.slice(split).trimStart();
  }
  return chunks;
}

async function handleOutbound(msg: ChannelOutboundMessage): Promise<void> {
  if (!sock) {
    console.warn("[whatsapp-ts] Not connected; dropping outbound message");
    return;
  }

  const parsed = parseJid(msg.chatJid);
  if (!parsed) {
    console.warn(`[whatsapp-ts] Cannot parse JID: ${msg.chatJid}`);
    return;
  }

  try {
    if (msg.type === "send" && msg.body) {
      const chunks = splitMessage(msg.body, 4000);
      for (const chunk of chunks) {
        await sock.sendMessage(parsed.waJid, { text: chunk });
      }
    } else if (msg.type === "typing") {
      await sock.sendPresenceUpdate(
        msg.isTyping ? "composing" : "paused",
        parsed.waJid
      );
    }
  } catch (err) {
    console.error(`[whatsapp-ts] Outbound delivery error for ${msg.chatJid}:`, err);
    errorCount++;
    lastError = String(err);
    throw err; // Re-throw so IPC quarantines the file
  }
}

// ─── Status reporter ──────────────────────────────────────────────────────────

startStatusReporter(
  (): ChannelStatusReport => ({
    protocol: "1",
    channelId: CHANNEL_ID,
    state: connectionState,
    since: stateChangedAt,
    details: null,
    lastMessageAt,
    errorCount,
    lastError,
  }),
  STATUS_INTERVAL_MS
);

// ─── Outbound poller ──────────────────────────────────────────────────────────

startOutboundPoller(handleOutbound, IPC_POLL_INTERVAL_MS);

// ─── Graceful shutdown ────────────────────────────────────────────────────────

async function shutdown(signal: string): Promise<void> {
  console.log(`[whatsapp-ts] Received ${signal}, shutting down…`);
  setState("stopped");
  stopStatusReporter();
  if (sock) {
    try { await sock.logout(); } catch { /* ignore */ }
    sock.end(undefined);
  }
  process.exit(0);
}

process.on("SIGTERM", () => void shutdown("SIGTERM"));
process.on("SIGINT", () => void shutdown("SIGINT"));

// ─── Connect ──────────────────────────────────────────────────────────────────

void connectToWhatsApp().catch((err) => {
  console.error("[whatsapp-ts] Fatal error during connect:", err);
  setState("failed", String(err));
  process.exit(1);
});
