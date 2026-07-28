import express, { type Request, type Response } from "express";
import {
  CloudAdapter,
  ConfigurationBotFrameworkAuthentication,
  TurnContext,
  ActivityTypes,
} from "botbuilder";
import type { ConversationReference } from "botbuilder";
import crypto from "crypto";
import {
  type ChannelInboundMessage,
  type ChannelOutboundMessage,
  type ChannelStatusReport,
  conversationJid,
  normalizeConversationId,
  parseJid,
} from "./types.js";
import {
  writeInboundMessage,
  startOutboundPoller,
  startStatusReporter,
  stopStatusReporter,
} from "./ipc.js";
import { upsertRef, getRef } from "./store.js";

// ─── Config ───────────────────────────────────────────────────────────────────

const APP_ID = requireEnv("MSTEAMS_APP_ID");
const APP_PASSWORD = requireEnv("MSTEAMS_APP_PASSWORD");
const TENANT_ID = process.env.MSTEAMS_TENANT_ID ?? "";
const APP_TYPE = (process.env.MSTEAMS_APP_TYPE ?? "MultiTenant") as "MultiTenant" | "SingleTenant";
const PORT = parseInt(process.env.PORT ?? "3978", 10);
const TRIGGER_PATTERN = process.env.TRIGGER_PATTERN ?? null;
const IPC_POLL_INTERVAL_MS = parseInt(process.env.IPC_POLL_INTERVAL_MS ?? "150", 10);
const STATUS_INTERVAL_MS = parseInt(process.env.STATUS_INTERVAL_MS ?? "30000", 10);
const CHANNEL_ID = process.env.NETBOT_CHANNEL_ID ?? "msteams-ts";

function requireEnv(name: string): string {
  const v = process.env[name];
  if (!v) throw new Error(`Missing required env var: ${name}`);
  return v;
}

// ─── State ────────────────────────────────────────────────────────────────────

let connectionState: ChannelStatusReport["state"] = "starting";
let stateChangedAt = new Date().toISOString();
let lastMessageAt: string | null = null;
let errorCount = 0;
let lastError: string | null = null;

function setState(s: ChannelStatusReport["state"], detail?: string): void {
  connectionState = s;
  stateChangedAt = new Date().toISOString();
  if (detail) lastError = detail;
  console.log(`[msteams-ts] state -> ${s}${detail ? `: ${detail}` : ""}`);
}

// ─── Bot Framework adapter ────────────────────────────────────────────────────

const botFrameworkAuth = new ConfigurationBotFrameworkAuthentication({
  MicrosoftAppId: APP_ID,
  MicrosoftAppPassword: APP_PASSWORD,
  MicrosoftAppTenantId: TENANT_ID || undefined,
  MicrosoftAppType: APP_TYPE,
});

const adapter = new CloudAdapter(botFrameworkAuth);

// Log and recover from turn errors; don't crash the process
adapter.onTurnError = async (context, error) => {
  console.error("[msteams-ts] Turn error:", error);
  errorCount++;
  lastError = String(error);
  try {
    await context.sendActivity("Sorry, something went wrong processing your message.");
  } catch {
    // ignore — don't cascade errors
  }
};

// ─── Teams activity helpers ───────────────────────────────────────────────────

type TeamsEntity = {
  type?: string;
  mentioned?: { id?: string; name?: string };
};

/** Returns true if the bot was @mentioned in this activity. */
function wasBotMentioned(context: TurnContext): boolean {
  const botId = context.activity.recipient?.id;
  if (!botId) return false;
  const entities = (context.activity.entities ?? []) as TeamsEntity[];
  return entities.some((e) => e.type === "mention" && e.mentioned?.id === botId);
}

/**
 * Strip Teams `<at>...</at>` mention tags from message text.
 * Teams wraps every @mention in an XML-like tag; the agent should not see these.
 */
function stripMentionTags(text: string): string {
  return text.replace(/<at[^>]*>.*?<\/at>/gi, "").trim();
}

/** Resolve a human-readable chat name from the Teams activity channel data. */
function resolveChatName(context: TurnContext): string | null {
  const channelData = context.activity.channelData as Record<string, unknown> | undefined;
  // Teams channel: prefer channel name, fall back to team name
  const channel = channelData?.["channel"] as { name?: string } | undefined;
  const team = channelData?.["team"] as { name?: string } | undefined;
  return channel?.name ?? team?.name ?? null;
}

// ─── Express server ───────────────────────────────────────────────────────────

const app = express();
app.use(express.json());

/** Health check — used by run.ps1 to verify the container is up. */
app.get("/health", (_req: Request, res: Response) => {
  res.json({ ok: true, state: connectionState, channelId: CHANNEL_ID });
});

/** Bot Framework webhook endpoint — Teams POSTs all activities here. */
app.post("/api/messages", async (req: Request, res: Response) => {
  await adapter.process(req, res, async (context) => {
    // Only handle Message activities; ignore ConversationUpdate, Typing, etc.
    if (context.activity.type !== ActivityTypes.Message) {
      return;
    }

    const rawConvId = context.activity.conversation?.id ?? "";
    const convId = normalizeConversationId(rawConvId);
    if (!convId) {
      console.warn("[msteams-ts] Activity has no conversation ID, skipping");
      return;
    }

    // Persist conversation reference for outbound proactive messaging
    const ref = TurnContext.getConversationReference(context.activity);
    upsertRef(convId, ref as Partial<ConversationReference>);

    const rawText = (context.activity.text ?? "").trim();
    if (!rawText) return;

    // Determine whether to respond:
    // - Personal chats (1:1 with the bot): always respond
    // - Group chats / channels: only when @mentioned or trigger pattern matches
    const convType = context.activity.conversation?.conversationType ?? "personal";
    const isPersonal = convType === "personal";
    const mentioned = wasBotMentioned(context);

    if (!isPersonal && !mentioned) {
      if (!TRIGGER_PATTERN || !new RegExp(TRIGGER_PATTERN, "i").test(rawText)) {
        return;
      }
    }

    // Remove @mention XML tags so the agent only sees the plain message text
    const body = stripMentionTags(rawText);
    if (!body) return;

    const jid = conversationJid(convId);
    const senderId = context.activity.from?.id ?? "unknown";
    const senderName = context.activity.from?.name ?? senderId;
    const isGroup = !isPersonal;

    // Get channel name from Teams channel data (group chats), or sender name (personal)
    const chatName = isGroup ? resolveChatName(context) : senderName;

    const inbound: ChannelInboundMessage = {
      protocol: "1",
      type: "message",
      id: crypto.randomUUID(),
      channelId: CHANNEL_ID,
      chatJid: jid,
      chatName: chatName ?? undefined,
      sender: senderId,
      senderName,
      body,
      timestamp: new Date().toISOString(),
      isGroup,
      mediaType: null,
      mediaRef: null,
    };

    try {
      writeInboundMessage(inbound);
      lastMessageAt = new Date().toISOString();
      console.log(`[msteams-ts] Message from ${senderName} (${jid}): ${body.slice(0, 80)}`);
    } catch (err) {
      console.error("[msteams-ts] Failed to write inbound message:", err);
      errorCount++;
      lastError = String(err);
    }
  });
});

// ─── Outbound IPC handler ─────────────────────────────────────────────────────

/**
 * Deliver an outbound message from the netbot orchestrator to Teams.
 *
 * Teams does not support push/streaming — we send proactively using the
 * stored conversation reference from the last inbound message on that JID.
 * The bot must have received at least one message before outbound works.
 */
async function handleOutbound(msg: ChannelOutboundMessage): Promise<void> {
  const convId = parseJid(msg.chatJid);
  if (!convId) {
    console.warn(`[msteams-ts] Cannot parse JID: ${msg.chatJid}`);
    return;
  }

  const ref = getRef(convId);
  if (!ref) {
    // No stored reference yet — the user hasn't messaged the bot first.
    // Log and skip rather than quarantine, since this is a timing issue not a protocol error.
    console.warn(`[msteams-ts] No stored conversation reference for: ${convId} — has the user messaged the bot yet?`);
    return;
  }

  try {
    if (msg.type === "send" && msg.body) {
      // Split long replies at Teams' ~4000-char soft limit to avoid truncation
      const chunks = splitMessage(msg.body, 4000);
      for (const chunk of chunks) {
        await adapter.continueConversationAsync(
          APP_ID,
          ref as Partial<ConversationReference>,
          async (context) => {
            await context.sendActivity({ type: ActivityTypes.Message, text: chunk });
          }
        );
      }
    }
    // typing: skip — Teams doesn't support bot-initiated typing indicators via proactive API
    // reaction: skip — Teams reaction API requires message ID which we don't track here
  } catch (err) {
    console.error(`[msteams-ts] Outbound delivery error for ${msg.chatJid}:`, err);
    errorCount++;
    lastError = String(err);
    throw err; // Re-throw so ipc.ts quarantines the file
  }
}

function splitMessage(text: string, limit: number): string[] {
  if (text.length <= limit) return [text];
  const chunks: string[] = [];
  let remaining = text;
  while (remaining.length > 0) {
    if (remaining.length <= limit) {
      chunks.push(remaining);
      break;
    }
    let split = remaining.lastIndexOf("\n", limit);
    if (split <= 0) split = limit;
    chunks.push(remaining.slice(0, split));
    remaining = remaining.slice(split).trimStart();
  }
  return chunks;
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
  console.log(`[msteams-ts] Received ${signal}, shutting down...`);
  setState("stopped");
  stopStatusReporter();
  process.exit(0);
}

process.on("SIGTERM", () => void shutdown("SIGTERM"));
process.on("SIGINT", () => void shutdown("SIGINT"));

// ─── Start Express server ─────────────────────────────────────────────────────

app.listen(PORT, () => {
  console.log(`[msteams-ts] Bot Framework webhook listening on http://0.0.0.0:${PORT}/api/messages`);
  console.log(`[msteams-ts] Health check: http://0.0.0.0:${PORT}/health`);
  setState("connected");
});
