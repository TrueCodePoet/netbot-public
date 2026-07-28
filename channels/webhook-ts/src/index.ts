import express, { type Request, type Response, type NextFunction } from "express";
import crypto from "crypto";
import {
  type ChannelInboundMessage,
  type ChannelOutboundMessage,
  type ChannelStatusReport,
  sourceJid,
  parseJid,
} from "./types.js";
import {
  writeInboundMessage,
  startOutboundPoller,
  startStatusReporter,
  stopStatusReporter,
} from "./ipc.js";

// ─── Config ───────────────────────────────────────────────────────────────────

const PORT = parseInt(process.env.WEBHOOK_PORT ?? "3979", 10);
const WEBHOOK_SECRET = process.env.WEBHOOK_SECRET ?? null;
const WEBHOOK_CALLBACK_URL = process.env.WEBHOOK_CALLBACK_URL ?? null;
const IPC_POLL_INTERVAL_MS = parseInt(process.env.IPC_POLL_INTERVAL_MS ?? "150", 10);
const STATUS_INTERVAL_MS = parseInt(process.env.STATUS_INTERVAL_MS ?? "30000", 10);
const CHANNEL_ID = process.env.NETBOT_CHANNEL_ID ?? "webhook-ts";
const REPLY_BUFFER_MAX = 50;
const SUPPORTED_MEDIA_TYPES = new Set<ChannelInboundMessage["mediaType"]>([
  "image",
  "audio",
  "video",
  "document",
  null,
]);

// ─── State ────────────────────────────────────────────────────────────────────

let connectionState: ChannelStatusReport["state"] = "starting";
let stateChangedAt = new Date().toISOString();
let lastMessageAt: string | null = null;
let errorCount = 0;
let lastError: string | null = null;

// Ring buffer: source → ordered array of reply strings (oldest-first)
const replyBuffer = new Map<string, string[]>();

function setState(s: ChannelStatusReport["state"], detail?: string): void {
  connectionState = s;
  stateChangedAt = new Date().toISOString();
  if (detail) lastError = detail;
  console.log(`[webhook-ts] state → ${s}${detail ? `: ${detail}` : ""}`);
}

// ─── Reply buffer helpers ─────────────────────────────────────────────────────

function bufferReply(source: string, text: string): void {
  if (!replyBuffer.has(source)) replyBuffer.set(source, []);
  const buf = replyBuffer.get(source)!;
  buf.push(text);
  if (buf.length > REPLY_BUFFER_MAX) buf.splice(0, buf.length - REPLY_BUFFER_MAX);
}

function flushReplies(source: string): string[] {
  const buf = replyBuffer.get(source) ?? [];
  replyBuffer.delete(source);
  return buf;
}

function normalizeMediaType(value: string | null | undefined): ChannelInboundMessage["mediaType"] {
  if (!value) return null;
  return SUPPORTED_MEDIA_TYPES.has(value as ChannelInboundMessage["mediaType"])
    ? (value as ChannelInboundMessage["mediaType"])
    : null;
}

// ─── Secret validation ────────────────────────────────────────────────────────

function validateSecret(req: Request): boolean {
  if (!WEBHOOK_SECRET) return true;
  const headerSecret = req.headers["x-webhook-secret"] as string | undefined;
  if (!headerSecret) return false;
  // Constant-time comparison
  try {
    return crypto.timingSafeEqual(
      Buffer.from(headerSecret),
      Buffer.from(WEBHOOK_SECRET)
    );
  } catch {
    return false;
  }
}

// ─── Express app ──────────────────────────────────────────────────────────────

const app = express();
app.use(express.json({ limit: "1mb" }));

// ── GET /health ───────────────────────────────────────────────────────────────
app.get("/health", (_req: Request, res: Response): void => {
  res.json({
    status: "ok",
    channelId: CHANNEL_ID,
    state: connectionState,
    since: stateChangedAt,
    lastMessageAt,
    errorCount,
    lastError,
    timestamp: new Date().toISOString(),
  });
});

// ── POST /message ─────────────────────────────────────────────────────────────
app.post("/message", (req: Request, res: Response): void => {
  if (!validateSecret(req)) {
    res.status(401).json({ error: "Invalid or missing X-Webhook-Secret" });
    return;
  }

  const body = req.body as Partial<{
    source: string;
    text: string;
    senderName: string;
    chatName: string;
    isGroup: boolean;
    mediaType: string;
    mediaRef: string;
  }>;

  if (!body.source || typeof body.source !== "string") {
    res.status(400).json({ error: "Missing required field: source" });
    return;
  }
  if (!body.text || typeof body.text !== "string") {
    res.status(400).json({ error: "Missing required field: text" });
    return;
  }

  const jid = sourceJid(body.source);
  const inbound: ChannelInboundMessage = {
    protocol: "1",
    type: "message",
    id: crypto.randomUUID(),
    channelId: CHANNEL_ID,
    chatJid: jid,
    chatName: body.chatName ?? body.source,
    sender: body.source,
    senderName: body.senderName ?? body.source,
    body: body.text,
    timestamp: new Date().toISOString(),
    isGroup: body.isGroup ?? false,
    mediaType: normalizeMediaType(body.mediaType),
    mediaRef: body.mediaRef ?? null,
  };

  try {
    writeInboundMessage(inbound);
    lastMessageAt = new Date().toISOString();
    res.status(202).json({ queued: true, chatJid: jid });
  } catch (err) {
    console.error("[webhook-ts] Failed to write inbound:", err);
    errorCount++;
    lastError = String(err);
    res.status(500).json({ error: "Internal error queuing message" });
  }
});

// ── GET /replies/:source ──────────────────────────────────────────────────────
app.get("/replies/:source", (req: Request, res: Response): void => {
  if (!validateSecret(req)) {
    res.status(401).json({ error: "Invalid or missing X-Webhook-Secret" });
    return;
  }

  const source = req.params.source;
  if (!source) {
    res.status(400).json({ error: "Missing source param" });
    return;
  }

  const replies = flushReplies(source);
  res.json({ source, replies, count: replies.length });
});

// ─── Catch-all 404 ───────────────────────────────────────────────────────────
app.use((_req: Request, res: Response): void => {
  res.status(404).json({ error: "Not found" });
});

// ─── Error handler ────────────────────────────────────────────────────────────
app.use((err: Error, _req: Request, res: Response, _next: NextFunction): void => {
  console.error("[webhook-ts] Unhandled error:", err);
  res.status(500).json({ error: "Internal server error" });
});

// ─── Outbound IPC handler ─────────────────────────────────────────────────────

async function handleOutbound(msg: ChannelOutboundMessage): Promise<void> {
  if (msg.type !== "send" || !msg.body) return;

  const parsed = parseJid(msg.chatJid);
  if (!parsed) {
    console.warn(`[webhook-ts] Cannot parse JID: ${msg.chatJid}`);
    return;
  }

  if (WEBHOOK_CALLBACK_URL) {
    // Push delivery
    try {
      const response = await fetch(WEBHOOK_CALLBACK_URL, {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          ...(WEBHOOK_SECRET ? { "X-Webhook-Secret": WEBHOOK_SECRET } : {}),
        },
        body: JSON.stringify({
          source: parsed.source,
          chatJid: msg.chatJid,
          text: msg.body,
          timestamp: new Date().toISOString(),
        }),
      });
      if (!response.ok) {
        console.warn(`[webhook-ts] Callback delivery failed: ${response.status}`);
        // Fall through to buffer as backup
        bufferReply(parsed.source, msg.body);
      }
    } catch (err) {
      console.error(`[webhook-ts] Callback delivery error:`, err);
      bufferReply(parsed.source, msg.body);
      errorCount++;
      lastError = String(err);
    }
  } else {
    // Pull delivery via ring buffer
    bufferReply(parsed.source, msg.body);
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

function shutdown(signal: string): void {
  console.log(`[webhook-ts] Received ${signal}, shutting down…`);
  setState("stopped");
  stopStatusReporter();
  server.close(() => process.exit(0));
  setTimeout(() => process.exit(1), 5000).unref();
}

process.on("SIGTERM", () => shutdown("SIGTERM"));
process.on("SIGINT", () => shutdown("SIGINT"));

// ─── Start HTTP server ────────────────────────────────────────────────────────

setState("starting");

const server = app.listen(PORT, () => {
  setState("connected");
  console.log(`[webhook-ts] Listening on port ${PORT}`);
  if (WEBHOOK_CALLBACK_URL) console.log(`[webhook-ts] Push delivery → ${WEBHOOK_CALLBACK_URL}`);
  else console.log(`[webhook-ts] Pull delivery via GET /replies/:source`);
});

server.on("error", (err) => {
  console.error("[webhook-ts] HTTP server error:", err);
  setState("failed", String(err));
  errorCount++;
  lastError = String(err);
  process.exit(1);
});
