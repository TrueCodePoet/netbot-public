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

/** Slack channel JID: C01234567 → C01234567@slack-ts */
export function channelJid(slackChannelId: string): string {
  return `${slackChannelId}@slack-ts`;
}

/** Slack DM JID: U01234567 → U01234567@slack-ts.dm */
export function dmJid(slackUserId: string): string {
  return `${slackUserId}@slack-ts.dm`;
}

/** Parse a slack-ts netbot JID back to a Slack channel/user ID. */
export function parseJid(jid: string): { id: string; isDm: boolean } | null {
  if (jid.endsWith("@slack-ts.dm")) {
    return { id: jid.slice(0, -"@slack-ts.dm".length), isDm: true };
  }
  if (jid.endsWith("@slack-ts")) {
    return { id: jid.slice(0, -"@slack-ts".length), isDm: false };
  }
  return null;
}
