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

// ─── JID helpers ─────────────────────────────────────────────────────────────

/** Telegram chat ID (number) → netbot JID: -1001234567890 → -1001234567890@telegram-ts */
export function chatJid(telegramChatId: number | string): string {
  return `${telegramChatId}@telegram-ts`;
}

/** Parse a telegram-ts netbot JID back to a Telegram chat ID. */
export function parseJid(jid: string): { chatId: string } | null {
  if (jid.endsWith("@telegram-ts")) {
    return { chatId: jid.slice(0, -"@telegram-ts".length) };
  }
  return null;
}
