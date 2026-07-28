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

// ─── JID helpers ─────────────────────────────────────────────────────────────

/** WA individual JID to netbot JID: 15551234567@s.whatsapp.net → 15551234567@whatsapp-ts */
export function dmJid(waJid: string): string {
  const id = waJid.split("@")[0];
  return `${id}@whatsapp-ts`;
}

/** WA group JID to netbot JID: 15551234567-1607890123@g.us → 15551234567-1607890123@whatsapp-ts.group */
export function groupJid(waJid: string): string {
  const id = waJid.split("@")[0];
  return `${id}@whatsapp-ts.group`;
}

/** Parse a whatsapp-ts netbot JID back to a Baileys-compatible WA JID. */
export function parseJid(jid: string): { waJid: string; isGroup: boolean } | null {
  if (jid.endsWith("@whatsapp-ts.group")) {
    const id = jid.slice(0, -"@whatsapp-ts.group".length);
    return { waJid: `${id}@g.us`, isGroup: true };
  }
  if (jid.endsWith("@whatsapp-ts")) {
    const id = jid.slice(0, -"@whatsapp-ts".length);
    return { waJid: `${id}@s.whatsapp.net`, isGroup: false };
  }
  return null;
}
