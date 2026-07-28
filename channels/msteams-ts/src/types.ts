// ─── IPC protocol types (must stay in sync with netbot.Core.Channels.ChannelIpcProtocol) ───

/** Message written by this container to $NETBOT_IPC_INBOUND/{ts}-{uuid}.json */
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
  timestamp: string; // ISO 8601
  isGroup: boolean;
  mediaType: "image" | "audio" | "video" | "document" | null;
  mediaRef: string | null;
}

/** Outbound action written by the orchestrator to $NETBOT_IPC_OUTBOUND/{ts}-{uuid}.json */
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

/** Written by this container to $NETBOT_IPC_STATUS/current.json */
export interface ChannelStatusReport {
  protocol: "1";
  channelId: string;
  state: "starting" | "connected" | "reconnecting" | "failed" | "stopped";
  since: string; // ISO 8601
  details: string | null;
  lastMessageAt: string | null;
  errorCount: number;
  lastError: string | null;
}

/**
 * Normalize a Teams conversation ID by stripping the ;messageid=... suffix.
 * The raw conversation ID from activities may include this suffix, but conversation
 * references are keyed on the bare ID.
 */
export function normalizeConversationId(raw: string): string {
  return raw.split(";")[0] ?? raw;
}

/** Teams conversation JID: {normalizedConversationId}@msteams-ts */
export function conversationJid(conversationId: string): string {
  return `${normalizeConversationId(conversationId)}@msteams-ts`;
}

/** Parse a msteams-ts JID back to a normalized conversation ID. */
export function parseJid(jid: string): string | null {
  if (jid.endsWith("@msteams-ts")) {
    return jid.slice(0, -"@msteams-ts".length);
  }
  return null;
}
