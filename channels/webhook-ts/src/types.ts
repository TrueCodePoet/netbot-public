// ─── IPC protocol types (must stay in sync with netbot.Core.Channels.ChannelIpcProtocol) ───

export interface ChannelInboundMessage {
  protocol: "1";
  type: "message";
  id: string;
  channelId: string;
  instanceId?: string;
  chatJid: string;
  chatName?: string;
  sender: string;
  senderName: string;
  body: string | null;
  timestamp: string;
  isGroup: boolean;
  mediaType: "image" | "audio" | "video" | "document" | null;
  mediaRef: string | null;
}

export interface ChannelOutboundMessage {
  protocol: "1";
  type: "send" | "typing" | "reaction";
  id: string;
  chatJid: string;
  body?: string | null;
  isTyping?: boolean | null;
  targetMessageId?: string | null;
  emoji?: string | null;
  timestamp: string;
}

export interface ChannelStatusReport {
  protocol: "1";
  channelId: string;
  state: "starting" | "connected" | "reconnecting" | "failed" | "stopped";
  since: string;
  details: string | null;
  lastMessageAt: string | null;
  errorCount: number;
  lastError: string | null;
}

// ─── Webhook request / reply types ───────────────────────────────────────────

/** POST /message request body */
export interface WebhookInboundRequest {
  sender: string;        // unique identifier for the sender (e.g. "user@example.com")
  body: string;          // message text
  source?: string;       // optional logical source name; defaults to sender
  isGroup?: boolean;     // defaults to false
  groupName?: string;    // optional name for group chats
  messageId?: string;    // optional idempotency key
}

// ─── JID helpers ─────────────────────────────────────────────────────────────

/** Sanitize a source string into a filesystem/JID-safe identifier. */
function sanitize(s: string): string {
  return s.replace(/[^a-zA-Z0-9_.-]/g, "_").slice(0, 64);
}

/** Source name → {source}@webhook-ts */
export function sourceJid(source: string): string {
  return `${sanitize(source)}@webhook-ts`;
}

/** Parse a webhook-ts netbot JID back to a source identifier. */
export function parseJid(jid: string): { source: string } | null {
  if (jid.endsWith("@webhook-ts")) {
    return { source: jid.slice(0, -"@webhook-ts".length) };
  }
  return null;
}
