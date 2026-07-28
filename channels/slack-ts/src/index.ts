import { App, type GenericMessageEvent } from "@slack/bolt";
import crypto from "crypto";
import {
  type ChannelInboundMessage,
  type ChannelOutboundMessage,
  type ChannelStatusReport,
  channelJid,
  dmJid,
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

const SLACK_BOT_TOKEN = requireEnv("SLACK_BOT_TOKEN");
const SLACK_SIGNING_SECRET = requireEnv("SLACK_SIGNING_SECRET");
const SLACK_APP_TOKEN = requireEnv("SLACK_APP_TOKEN");
const TRIGGER_PATTERN = process.env.TRIGGER_PATTERN ?? null;
const IPC_POLL_INTERVAL_MS = parseInt(process.env.IPC_POLL_INTERVAL_MS ?? "150", 10);
const STATUS_INTERVAL_MS = parseInt(process.env.STATUS_INTERVAL_MS ?? "30000", 10);
const CHANNEL_ID = process.env.NETBOT_CHANNEL_ID ?? "slack-ts";

// ─── State ────────────────────────────────────────────────────────────────────

let connectionState: ChannelStatusReport["state"] = "starting";
let stateChangedAt = new Date().toISOString();
let lastMessageAt: string | null = null;
let errorCount = 0;
let lastError: string | null = null;
let botUserId: string | null = null;

function setState(s: ChannelStatusReport["state"], detail?: string): void {
  connectionState = s;
  stateChangedAt = new Date().toISOString();
  if (detail) lastError = detail;
  console.log(`[slack-ts] state → ${s}${detail ? `: ${detail}` : ""}`);
}

// ─── Bolt App ─────────────────────────────────────────────────────────────────

const app = new App({
  token: SLACK_BOT_TOKEN,
  signingSecret: SLACK_SIGNING_SECRET,
  socketMode: true,
  appToken: SLACK_APP_TOKEN,
  // Suppress the default logger noise
  logLevel: (process.env.SLACK_LOG_LEVEL ?? "error") as Parameters<typeof App>[0]["logLevel"],
});

// ─── Inbound messages ─────────────────────────────────────────────────────────

app.message(async ({ message, client }) => {
  // Only process proper user messages
  const msg = message as GenericMessageEvent;
  if (msg.subtype) return; // bot_message, message_changed, etc.
  if (!msg.text) return;
  if (msg.bot_id) return; // from a bot integration
  if (botUserId && msg.user === botUserId) return; // ourselves

  const text = msg.text;
  const isIm = msg.channel_type === "im";

  // In channels: require @mention or TRIGGER_PATTERN; in DMs always respond
  if (!isIm) {
    const mentioned = botUserId && text.includes(`<@${botUserId}>`);
    const triggered = TRIGGER_PATTERN && new RegExp(TRIGGER_PATTERN, "i").test(text);
    if (!mentioned && !triggered) return;
  }

  // Clean @mention from text
  const cleanText = botUserId
    ? text.replace(new RegExp(`<@${botUserId}>\\s*`, "g"), "").trim()
    : text;

  // Determine chat JID: DM channel starts with "D", regular channel with "C"
  const jid = isIm ? dmJid(msg.user) : channelJid(msg.channel);

  // Resolve channel name for context
  let chatName: string | undefined;
  try {
    const info = await client.conversations.info({ channel: msg.channel });
    const ch = info.channel as { name?: string };
    chatName = ch?.name ?? undefined;
  } catch {
    // non-critical
  }

  // Resolve user display name
  let senderName = msg.user;
  try {
    const userInfo = await client.users.info({ user: msg.user });
    const user = userInfo.user as { real_name?: string; name?: string } | undefined;
    senderName = user?.real_name ?? user?.name ?? msg.user;
  } catch {
    // non-critical
  }

  const inbound: ChannelInboundMessage = {
    protocol: "1",
    type: "message",
    id: msg.ts ?? crypto.randomUUID(),
    channelId: CHANNEL_ID,
    chatJid: jid,
    chatName,
    sender: msg.user,
    senderName,
    body: cleanText || text,
    timestamp: new Date(parseFloat(msg.ts ?? "0") * 1000).toISOString(),
    isGroup: !isIm,
    mediaType: null,
    mediaRef: null,
  };

  try {
    writeInboundMessage(inbound);
    lastMessageAt = new Date().toISOString();
  } catch (err) {
    console.error("[slack-ts] Failed to write inbound:", err);
    errorCount++;
    lastError = String(err);
  }
});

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
    console.warn(`[slack-ts] Cannot parse JID: ${msg.chatJid}`);
    return;
  }

  try {
    if (msg.type === "send" && msg.body) {
      const chunks = splitMessage(msg.body, 4000);
      for (const chunk of chunks) {
        await app.client.chat.postMessage({
          channel: parsed.id,
          text: chunk,
          mrkdwn: true,
        });
      }
    }
    // Note: Slack doesn't expose a typing indicator API for bots via Web API;
    // we silently ignore typing messages.
  } catch (err) {
    console.error(`[slack-ts] Outbound delivery error for ${msg.chatJid}:`, err);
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
  console.log(`[slack-ts] Received ${signal}, shutting down…`);
  setState("stopped");
  stopStatusReporter();
  await app.stop();
  process.exit(0);
}

process.on("SIGTERM", () => void shutdown("SIGTERM"));
process.on("SIGINT", () => void shutdown("SIGINT"));

// ─── Launch ───────────────────────────────────────────────────────────────────

setState("starting");

void (async () => {
  try {
    await app.start();
    const authResult = await app.client.auth.test();
    botUserId = authResult.user_id as string ?? null;
    setState("connected");
    console.log(`[slack-ts] Connected as ${authResult.user} (${botUserId}) to ${authResult.team}`);
  } catch (err) {
    console.error("[slack-ts] Failed to start:", err);
    setState("failed", String(err));
    process.exit(1);
  }
})();
