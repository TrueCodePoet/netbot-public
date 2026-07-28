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

// ─── Signal REST API types ────────────────────────────────────────────────────

/** One envelope from GET /v1/receive/{phone} */
export interface SignalEnvelope {
  envelope: {
    source: string;
    sourceNumber: string;
    sourceUuid: string;
    sourceName: string;
    sourceDevice: number;
    timestamp: number;
    dataMessage?: {
      timestamp: number;
      message: string | null;
      expiresInSeconds: number;
      groupInfo?: { groupId: string; type: string };
    };
    syncMessage?: unknown;
    receiptMessage?: unknown;
  };
  account: string;
}

// ─── JID helpers ─────────────────────────────────────────────────────────────

/** DM: phone number → {phone}@signal-ts */
export function dmJid(phoneNumber: string): string {
  return `${phoneNumber}@signal-ts`;
}

/** Group: groupId (base64) → {sanitized}@signal-ts.group */
export function groupJid(groupId: string): string {
  // GroupId can contain +/= — sanitize for filesystem-safe JID
  const safe = groupId.replace(/[^a-zA-Z0-9_-]/g, "_");
  return `${safe}@signal-ts.group`;
}

/** Parse a signal-ts netbot JID back to a recipient for the REST API. */
export function parseJid(jid: string): { recipient: string; isGroup: boolean } | null {
  if (jid.endsWith("@signal-ts.group")) {
    // Groups: recipient is the group ID  — stored as JID prefix (sanitized, not reversible perfectly)
    const id = jid.slice(0, -"@signal-ts.group".length);
    return { recipient: id, isGroup: true };
  }
  if (jid.endsWith("@signal-ts")) {
    const phone = jid.slice(0, -"@signal-ts".length);
    return { recipient: phone, isGroup: false };
  }
  return null;
}
