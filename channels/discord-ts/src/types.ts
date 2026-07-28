// ─── IPC protocol types (must stay in sync with netbot.Core.Channels.ChannelIpcProtocol) ───

export interface ChannelInboundMessageV1 {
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

export interface ChannelMessageBody {
  text?: string | null;
}

export interface ChannelAssetDescriptor {
  assetId: string;
  kind: string;
  name?: string | null;
  contentType?: string | null;
  sizeBytes?: number | null;
  stagedPath: string;
  previewText?: string | null;
  sha256?: string | null;
}

export interface ChannelReplyReference {
  messageId?: string | null;
  sender?: string | null;
  excerpt?: string | null;
}

export interface ChannelInboundMessageV2 {
  protocol: "2";
  kind: "message";
  type: "message.create";
  id: string;
  channelId: string;
  instanceId?: string;
  chatJid: string;
  chatName?: string;
  sender: string;
  senderName: string;
  body?: ChannelMessageBody | null;
  timestamp: string;
  isGroup: boolean;
  replyTo?: ChannelReplyReference | null;
  assets: ChannelAssetDescriptor[];
}

export type ChannelInboundMessage = ChannelInboundMessageV1 | ChannelInboundMessageV2;

export interface ChannelOutboundMessageV1 {
  protocol: "1";
  type: "send" | "typing" | "reaction" | "progress";
  id: string;
  chatJid: string;
  dedupeKey?: string | null;
  body?: string | null;
  isTyping?: boolean | null;
  targetMessageId?: string | null;
  emoji?: string | null;
  progressKey?: string | null;
  isCompleted?: boolean | null;
  timestamp: string;
}

export interface ChannelReplyPresentation {
  replyToMessageId?: string | null;
  preferEphemeral?: boolean;
}

export interface ChannelTypingState {
  isTyping: boolean;
}

export interface ChannelLiveProgress {
  current?: number | null;
  total?: number | null;
  unit?: string | null;
  percent?: number | null;
}

export interface ChannelLiveActivity {
  liveId: string;
  surface: string;
  mode: "replace" | "append" | "ephemeral";
  state: "pending" | "running" | "completed" | "failed" | "cancelled";
  text?: string | null;
  iconHint?: string | null;
  progress?: ChannelLiveProgress | null;
  fallbackText?: string | null;
}

export interface ChannelFallbackPolicy {
  allowExternalUrl: boolean;
  allowTextOnly: boolean;
  textTemplate?: string | null;
}

export interface ChannelOutboundEnvelopeV2 {
  protocol: "2";
  kind: "action";
  type: "message.create" | "message.react" | "typing.set" | "live.begin" | "live.update" | "live.end" | "asset.publish";
  id: string;
  channelId: string;
  instanceId?: string | null;
  chatJid: string;
  dedupeKey?: string | null;
  timestamp: string;
  body?: ChannelMessageBody | null;
  presentation?: ChannelReplyPresentation | null;
  targetMessageId?: string | null;
  emoji?: string | null;
  typing?: ChannelTypingState | null;
  live?: ChannelLiveActivity | null;
  asset?: ChannelAssetDescriptor | null;
  fallback?: ChannelFallbackPolicy | null;
}

export type ChannelOutboundMessage = ChannelOutboundMessageV1 | ChannelOutboundEnvelopeV2;

export interface ChannelStatusReport {
  protocol: "1" | "2";
  channelId: string;
  instanceId?: string | null;
  state: "starting" | "connected" | "reconnecting" | "failed" | "stopped";
  since: string;
  details: string | null;
  lastMessageAt: string | null;
  errorCount: number;
  lastError: string | null;
  kind?: "status" | null;
  type?: "connection.state" | null;
}

export interface ChannelDeliveryReceipt {
  protocol: "2";
  kind: "receipt";
  type: "delivery.result";
  id: string;
  channelId: string;
  instanceId?: string | null;
  chatJid: string;
  actionId: string;
  result: "accepted" | "delivered" | "replaced" | "completed" | "failed" | "skipped";
  channelMessageId?: string | null;
  fallbackMode?: string | null;
  timestamp: string;
  detail?: string | null;
}

/** Discord guild channel JID: {discordChannelId}@discord-ts */
export function guildChannelJid(channelId: string): string {
  return `${channelId}@discord-ts`;
}

/** Discord DM JID: {userId}@discord-ts.dm */
export function dmJid(userId: string): string {
  return `${userId}@discord-ts.dm`;
}

/** Parse a discord-ts JID back to a Discord channel/user ID. */
export function parseJid(jid: string): { id: string; isDm: boolean } | null {
  if (jid.endsWith("@discord-ts.dm")) {
    return { id: jid.slice(0, -"@discord-ts.dm".length), isDm: true };
  }
  if (jid.endsWith("@discord-ts")) {
    return { id: jid.slice(0, -"@discord-ts".length), isDm: false };
  }
  return null;
}
