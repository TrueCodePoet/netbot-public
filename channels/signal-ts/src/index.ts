import crypto from "crypto";
import {
  type ChannelInboundMessage,
  type ChannelOutboundMessage,
  type ChannelStatusReport,
  type SignalEnvelope,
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

function requireEnv(name: string): string {
  const v = process.env[name];
  if (!v) throw new Error(`Missing required env var: ${name}`);
  return v;
}

const PHONE_NUMBER = requireEnv("SIGNAL_PHONE_NUMBER");
const API_URL = requireEnv("SIGNAL_API_URL").replace(/\/$/, "");
const TRIGGER_PATTERN = process.env.TRIGGER_PATTERN ?? null;
const POLL_INTERVAL_MS = parseInt(process.env.POLL_INTERVAL_MS ?? "2000", 10);
const IPC_POLL_INTERVAL_MS = parseInt(process.env.IPC_POLL_INTERVAL_MS ?? "150", 10);
const STATUS_INTERVAL_MS = parseInt(process.env.STATUS_INTERVAL_MS ?? "30000", 10);
const CHANNEL_ID = process.env.NETBOT_CHANNEL_ID ?? "signal-ts";

// ─── State ────────────────────────────────────────────────────────────────────

let connectionState: ChannelStatusReport["state"] = "starting";
let stateChangedAt = new Date().toISOString();
let lastMessageAt: string | null = null;
let errorCount = 0;
let lastError: string | null = null;
let consecutiveErrors = 0;

function setState(s: ChannelStatusReport["state"], detail?: string): void {
  connectionState = s;
  stateChangedAt = new Date().toISOString();
  if (detail) lastError = detail;
  console.log(`[signal-ts] state → ${s}${detail ? `: ${detail}` : ""}`);
}

// ─── Inbound polling ─────────────────────────────────────────────────────────

async function pollInbound(): Promise<void> {
  let response: Response;
  try {
    response = await fetch(`${API_URL}/v1/receive/${encodeURIComponent(PHONE_NUMBER)}`, {
      headers: { Accept: "application/json" },
    });
  } catch (err) {
    consecutiveErrors++;
    if (consecutiveErrors >= 3) {
      setState("reconnecting", `signal-cli REST API unreachable: ${err}`);
    }
    errorCount++;
    lastError = String(err);
    return;
  }

  if (!response.ok) {
    consecutiveErrors++;
    const body = await response.text().catch(() => "");
    setState("reconnecting", `HTTP ${response.status}: ${body.slice(0, 120)}`);
    errorCount++;
    lastError = `HTTP ${response.status}`;
    return;
  }

  // Reset error streak on success
  if (consecutiveErrors > 0 && connectionState !== "connected") {
    setState("connected");
    consecutiveErrors = 0;
  }
  consecutiveErrors = 0;

  let envelopes: SignalEnvelope[];
  try {
    envelopes = (await response.json()) as SignalEnvelope[];
  } catch {
    return; // Empty body on some versions of signal-cli
  }

  if (!Array.isArray(envelopes)) return;

  for (const env of envelopes) {
    const dm = env.envelope.dataMessage;
    if (!dm || !dm.message) continue;

    const body = dm.message;

    // Apply trigger pattern filter if set
    if (TRIGGER_PATTERN && !new RegExp(TRIGGER_PATTERN, "i").test(body)) continue;

    const isGroup = !!dm.groupInfo?.groupId;
    const chatJid = isGroup
      ? groupJid(dm.groupInfo!.groupId)
      : dmJid(env.envelope.sourceNumber ?? env.envelope.source);

    const inbound: ChannelInboundMessage = {
      protocol: "1",
      type: "message",
      id: `${env.envelope.timestamp}-${crypto.randomUUID()}`,
      channelId: CHANNEL_ID,
      chatJid,
      sender: env.envelope.sourceNumber ?? env.envelope.source,
      senderName: env.envelope.sourceName ?? env.envelope.source,
      body,
      timestamp: new Date(env.envelope.timestamp).toISOString(),
      isGroup,
      mediaType: null,
      mediaRef: null,
    };

    try {
      writeInboundMessage(inbound);
      lastMessageAt = new Date().toISOString();
    } catch (err) {
      console.error("[signal-ts] Failed to write inbound:", err);
      errorCount++;
      lastError = String(err);
    }
  }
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
  const parsed = parseJid(msg.chatJid);
  if (!parsed) {
    console.warn(`[signal-ts] Cannot parse JID: ${msg.chatJid}`);
    return;
  }

  try {
    if (msg.type === "send" && msg.body) {
      const chunks = splitMessage(msg.body, 4000);
      for (const chunk of chunks) {
        const payload = parsed.isGroup
          ? { message: chunk, number: PHONE_NUMBER, recipients: [parsed.recipient] }
          : { message: chunk, number: PHONE_NUMBER, recipients: [parsed.recipient] };

        const response = await fetch(`${API_URL}/v2/send`, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify(payload),
        });

        if (!response.ok) {
          const body = await response.text().catch(() => "");
          throw new Error(`HTTP ${response.status}: ${body.slice(0, 120)}`);
        }
      }
    } else if (msg.type === "typing") {
      await fetch(
        `${API_URL}/v1/typing/${encodeURIComponent(PHONE_NUMBER)}`,
        {
          method: "PUT",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ recipient: parsed.recipient }),
        }
      );
    }
  } catch (err) {
    console.error(`[signal-ts] Outbound delivery error for ${msg.chatJid}:`, err);
    errorCount++;
    lastError = String(err);
    throw err;
  }
}

// ─── Status reporter ──────────────────────────────────────────────────────────

startStatusReporter(
  (): ChannelStatusReport => ({
    protocol: "1",
    channelId: CHANNEL_ID,
    state: connectionState,
    since: stateChangedAt,
    details: `polling ${API_URL}`,
    lastMessageAt,
    errorCount,
    lastError,
  }),
  STATUS_INTERVAL_MS
);

// ─── Outbound poller ──────────────────────────────────────────────────────────

startOutboundPoller(handleOutbound, IPC_POLL_INTERVAL_MS);

// ─── Graceful shutdown ────────────────────────────────────────────────────────

let inboundTimer: ReturnType<typeof setInterval> | null = null;

async function shutdown(signal: string): Promise<void> {
  console.log(`[signal-ts] Received ${signal}, shutting down…`);
  setState("stopped");
  stopStatusReporter();
  if (inboundTimer) clearInterval(inboundTimer);
  process.exit(0);
}

process.on("SIGTERM", () => void shutdown("SIGTERM"));
process.on("SIGINT", () => void shutdown("SIGINT"));

// ─── Startup ──────────────────────────────────────────────────────────────────

console.log(`[signal-ts] Starting — polling ${API_URL} for ${PHONE_NUMBER}`);
setState("starting");

// Test connectivity on startup
fetch(`${API_URL}/v1/health`)
  .then((r) => {
    if (r.ok) {
      setState("connected");
      console.log("[signal-ts] signal-cli REST API reachable");
    } else {
      setState("reconnecting", `health check HTTP ${r.status}`);
    }
  })
  .catch((err) => {
    setState("reconnecting", `signal-cli REST API not reachable: ${err}`);
    console.error("[signal-ts] signal-cli REST API not reachable:", err);
  });

// Start polling for inbound messages
inboundTimer = setInterval(() => void pollInbound(), POLL_INTERVAL_MS);
