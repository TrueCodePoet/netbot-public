import { Telegraf, type Context } from "telegraf";
import crypto from "crypto";
import {
  type ChannelInboundMessage,
  type ChannelOutboundMessage,
  type ChannelStatusReport,
  chatJid,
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

const BOT_TOKEN = requireEnv("TELEGRAM_BOT_TOKEN");
const TRIGGER_PATTERN = process.env.TRIGGER_PATTERN ?? null;
const IPC_POLL_INTERVAL_MS = parseInt(process.env.IPC_POLL_INTERVAL_MS ?? "150", 10);
const STATUS_INTERVAL_MS = parseInt(process.env.STATUS_INTERVAL_MS ?? "30000", 10);
const CHANNEL_ID = process.env.NETBOT_CHANNEL_ID ?? "telegram-ts";

// ─── State ────────────────────────────────────────────────────────────────────

let connectionState: ChannelStatusReport["state"] = "starting";
let stateChangedAt = new Date().toISOString();
let lastMessageAt: string | null = null;
let errorCount = 0;
let lastError: string | null = null;
let botUsername: string | null = null;

function setState(s: ChannelStatusReport["state"], detail?: string): void {
  connectionState = s;
  stateChangedAt = new Date().toISOString();
  if (detail) lastError = detail;
  console.log(`[telegram-ts] state → ${s}${detail ? `: ${detail}` : ""}`);
}

// ─── Bot ──────────────────────────────────────────────────────────────────────

const bot = new Telegraf(BOT_TOKEN);

function shouldRespond(ctx: Context, text: string): boolean {
  const chat = ctx.chat;
  if (!chat) return false;
  // Always respond in private chats
  if (chat.type === "private") return true;
  // In groups/supergroups: respond if @mentioned or TRIGGER_PATTERN matches
  if (botUsername && text.includes(`@${botUsername}`)) return true;
  if (TRIGGER_PATTERN && new RegExp(TRIGGER_PATTERN, "i").test(text)) return true;
  return false;
}

function buildInbound(ctx: Context, text: string): ChannelInboundMessage {
  const chat = ctx.chat!;
  const from = ctx.from!;
  const isGroup = chat.type !== "private";
  const name = "title" in chat ? chat.title : `${from.first_name ?? ""} ${from.last_name ?? ""}`.trim();

  return {
    protocol: "1",
    type: "message",
    id: ctx.message?.message_id?.toString() ?? crypto.randomUUID(),
    channelId: CHANNEL_ID,
    chatJid: chatJid(chat.id),
    chatName: name ?? undefined,
    sender: String(from.id),
    senderName: from.username ?? from.first_name ?? String(from.id),
    body: text,
    timestamp: new Date().toISOString(),
    isGroup,
    mediaType: null,
    mediaRef: null,
  };
}

bot.on("text", (ctx) => {
  const text = ctx.message.text;
  if (!shouldRespond(ctx, text)) return;

  try {
    writeInboundMessage(buildInbound(ctx, text));
    lastMessageAt = new Date().toISOString();
  } catch (err) {
    console.error("[telegram-ts] Failed to write inbound:", err);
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
    console.warn(`[telegram-ts] Cannot parse JID: ${msg.chatJid}`);
    return;
  }

  const chatId = parseInt(parsed.chatId, 10);
  if (isNaN(chatId)) {
    console.warn(`[telegram-ts] Invalid chat ID in JID: ${msg.chatJid}`);
    return;
  }

  try {
    if (msg.type === "send" && msg.body) {
      const chunks = splitMessage(msg.body, 4096);
      for (const chunk of chunks) {
        await bot.telegram.sendMessage(chatId, chunk, { parse_mode: "Markdown" });
      }
    } else if (msg.type === "typing" && msg.isTyping !== false) {
      await bot.telegram.sendChatAction(chatId, "typing");
    }
  } catch (err) {
    console.error(`[telegram-ts] Outbound delivery error for ${msg.chatJid}:`, err);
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
  console.log(`[telegram-ts] Received ${signal}, shutting down…`);
  setState("stopped");
  stopStatusReporter();
  bot.stop(signal);
  process.exit(0);
}

process.on("SIGTERM", () => void shutdown("SIGTERM"));
process.on("SIGINT", () => void shutdown("SIGINT"));

// ─── Launch ───────────────────────────────────────────────────────────────────

setState("starting");

bot.launch({
  allowedUpdates: ["message", "callback_query"],
}).then(async () => {
  const me = await bot.telegram.getMe();
  botUsername = me.username ?? null;
  setState("connected");
  console.log(`[telegram-ts] Connected as @${me.username}`);
}).catch((err: unknown) => {
  console.error("[telegram-ts] Failed to launch:", err);
  setState("failed", String(err));
  process.exit(1);
});
