import {
  AttachmentBuilder,
  Client,
  GatewayIntentBits,
  Partials,
  Message,
  REST,
  Routes,
  SlashCommandBuilder,
  Interaction,
  ChatInputCommandInteraction,
  TextChannel,
  DMChannel,
  ChannelType,
} from "discord.js";
import fs from "fs";
import path from "path";
import {
  joinVoiceChannel,
  VoiceConnectionStatus,
  entersState,
  getVoiceConnection,
  DiscordGatewayAdapterCreator,
} from "@discordjs/voice";
import {
  ChannelDeliveryReceipt,
  ChannelInboundMessageV2,
  ChannelLiveActivity,
  ChannelOutboundEnvelopeV2,
  ChannelOutboundMessage,
  ChannelOutboundMessageV1,
  ChannelStatusReport,
  guildChannelJid,
  dmJid,
  parseJid,
} from "./types.js";
import {
  resolveIpcPath,
  writeInboundMessage,
  writeReceipt,
  startOutboundPoller,
  startStatusReporter,
  stopStatusReporter,
} from "./ipc.js";

// ─── Config ───────────────────────────────────────────────────────────────────

const BOT_TOKEN = requireEnv("BOT_TOKEN");
const CLIENT_ID = requireEnv("CLIENT_ID");
const GUILD_ID = process.env.GUILD_ID ?? null;
const TRIGGER_PATTERN = process.env.TRIGGER_PATTERN ?? null;
const IPC_POLL_INTERVAL_MS = parseInt(process.env.IPC_POLL_INTERVAL_MS ?? "150", 10);
const STATUS_INTERVAL_MS = parseInt(process.env.STATUS_INTERVAL_MS ?? "30000", 10);
const CHANNEL_ID = process.env.NETBOT_CHANNEL_ID ?? "discord-ts";
const CHANNEL_INSTANCE_ID = process.env.NETBOT_CHANNEL_INSTANCE_ID ?? CHANNEL_ID;
const IPC_ROOT = process.env.NETBOT_IPC_ROOT ?? "/ipc";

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
const recentOutboundKeys = new Map<string, number>();
const progressMessages = new Map<string, string>();
const LIVE_HEARTBEAT_INTERVAL_MS = 5_000;

type LiveMessageState = {
  channel: TextChannel | DMChannel;
  messageId: string;
  live: ChannelLiveActivity;
  startedAtMs: number;
  timer?: ReturnType<typeof setInterval>;
};

const liveMessages = new Map<string, LiveMessageState>();
const RECENT_OUTBOUND_TTL_MS = 8_000;

function progressMapKey(chatJid: string, progressKey: string): string {
  return `${chatJid}:${progressKey}`;
}

function setState(s: ChannelStatusReport["state"], detail?: string): void {
  connectionState = s;
  stateChangedAt = new Date().toISOString();
  if (detail) lastError = detail;
  console.log(`[discord-ts] state → ${s}${detail ? `: ${detail}` : ""}`);
}

function pruneRecentOutbound(nowMs: number): void {
  for (const [key, seenAt] of recentOutboundKeys) {
    if (nowMs - seenAt > RECENT_OUTBOUND_TTL_MS) {
      recentOutboundKeys.delete(key);
    }
  }
}

function shouldSkipOutbound(msg: ChannelOutboundMessage): boolean {
  const dedupePayload = getDedupePayload(msg);
  if (!dedupePayload) {
    return false;
  }

  const nowMs = Date.now();
  pruneRecentOutbound(nowMs);

  const dedupeKey = dedupePayload;
  const seenAt = recentOutboundKeys.get(dedupeKey);
  if (typeof seenAt === "number" && nowMs - seenAt <= RECENT_OUTBOUND_TTL_MS) {
    console.warn(`[discord-ts] Skipping duplicate outbound send for ${msg.chatJid}`);
    return true;
  }

  recentOutboundKeys.set(dedupeKey, nowMs);
  return false;
}

function getDedupePayload(msg: ChannelOutboundMessage): string | null {
  if (msg.protocol === "1") {
    if (msg.type !== "send" || !msg.body) {
      return null;
    }

    return `${msg.type}|${msg.chatJid}|${msg.body.trim()}`;
  }

  if (msg.type !== "message.create" || !msg.body?.text) {
    return null;
  }

  return `${msg.type}|${msg.chatJid}|${msg.body.text.trim()}`;
}

function clearLiveMessageState(liveId: string): LiveMessageState | undefined {
  const existing = liveMessages.get(liveId);
  if (existing?.timer) {
    clearInterval(existing.timer);
  }

  liveMessages.delete(liveId);
  return existing;
}

function resolveLiveIcon(live: ChannelLiveActivity): string {
  if (live.state === "completed") {
    return "✅";
  }

  if (live.state === "failed") {
    return "⚠️";
  }

  if (live.state === "cancelled") {
    return "🛑";
  }

  switch (live.iconHint) {
    case "thinking":
      return "⏳";
    case "tool":
      return "🛠️";
    case "drafting":
      return "✍️";
    case "success":
      return "✅";
    default:
      return live.state === "pending" ? "⏳" : "🔄";
  }
}

function formatLiveProgress(live: ChannelLiveActivity, elapsedMs: number): string | null {
  if (typeof live.progress?.percent === "number") {
    return `${Math.round(live.progress.percent)}%`;
  }

  if (typeof live.progress?.current === "number" && typeof live.progress?.total === "number") {
    const unit = live.progress.unit?.trim();
    return unit
      ? `${live.progress.current}/${live.progress.total} ${unit}`
      : `${live.progress.current}/${live.progress.total}`;
  }

  if (typeof live.progress?.current === "number") {
    const unit = live.progress.unit?.trim();
    return unit ? `${live.progress.current} ${unit}` : `${live.progress.current}`;
  }

  if ((live.state === "pending" || live.state === "running") && elapsedMs >= LIVE_HEARTBEAT_INTERVAL_MS) {
    return `${Math.max(1, Math.floor(elapsedMs / 1000))}s`;
  }

  return null;
}

function formatLiveContent(live: ChannelLiveActivity, elapsedMs: number): string {
  const icon = resolveLiveIcon(live);
  const baseText = (live.text ?? live.fallbackText ?? "").trim();
  const progressText = formatLiveProgress(live, elapsedMs);

  if (baseText && progressText) {
    return `${icon} ${baseText} [${progressText}]`;
  }

  if (baseText) {
    return `${icon} ${baseText}`;
  }

  if (progressText) {
    return `${icon} ${progressText}`;
  }

  return icon;
}

function ensureLiveHeartbeat(liveId: string): void {
  const state = liveMessages.get(liveId);
  if (!state || state.timer || state.live.mode !== "replace") {
    return;
  }

  state.timer = setInterval(() => {
    void refreshLiveMessage(liveId);
  }, LIVE_HEARTBEAT_INTERVAL_MS);
}

async function finalizeLiveMessage(liveId: string): Promise<void> {
  const state = liveMessages.get(liveId);
  if (!state) {
    return;
  }

  try {
    const existing = await state.channel.messages.fetch(state.messageId);
    await existing.delete();
    clearLiveMessageState(liveId);
    return;
  } catch {
    // Fall through and try to leave the sidecar in a terminal state instead.
  }

  const latestState = liveMessages.get(liveId);
  if (!latestState) {
    return;
  }

  const content = formatLiveContent(latestState.live, Date.now() - latestState.startedAtMs);
  if (!content) {
    return;
  }

  try {
    const existing = await latestState.channel.messages.fetch(latestState.messageId);
    if (existing.content !== content) {
      await existing.edit(content);
    }
    clearLiveMessageState(liveId);
  } catch {
    // Keep terminal state in memory so the heartbeat timer can retry cleanup.
  }
}

async function refreshLiveMessage(liveId: string): Promise<void> {
  const state = liveMessages.get(liveId);
  if (!state) {
    return;
  }

  if (state.live.state === "completed" || state.live.state === "cancelled") {
    await finalizeLiveMessage(liveId);
    return;
  }

  try {
    const existing = await state.channel.messages.fetch(state.messageId);
    const content = formatLiveContent(state.live, Date.now() - state.startedAtMs);
    if (existing.content !== content) {
      await existing.edit(content);
    }
  } catch {
    clearLiveMessageState(liveId);
  }
}

// ─── Slash command definitions ────────────────────────────────────────────────

const commands = [
  new SlashCommandBuilder()
    .setName("reset")
    .setDescription("Reset the current session / conversation history"),
  new SlashCommandBuilder()
    .setName("status")
    .setDescription("Show agent status"),
  new SlashCommandBuilder()
    .setName("model")
    .setDescription("Switch the AI model")
    .addStringOption((o) =>
      o.setName("name").setDescription("Model name (e.g. gpt-4o-mini)").setRequired(true)
    ),
  new SlashCommandBuilder()
    .setName("voice")
    .setDescription("Voice channel management")
    .addSubcommand((s) => s.setName("join").setDescription("Join your current voice channel"))
    .addSubcommand((s) => s.setName("leave").setDescription("Leave the voice channel")),
].map((c) => c.toJSON());

async function registerSlashCommands(): Promise<void> {
  const rest = new REST({ version: "10" }).setToken(BOT_TOKEN);
  try {
    const route = GUILD_ID
      ? Routes.applicationGuildCommands(CLIENT_ID, GUILD_ID)
      : Routes.applicationCommands(CLIENT_ID);
    await rest.put(route, { body: commands });
    console.log(`[discord-ts] Slash commands registered (${GUILD_ID ? `guild ${GUILD_ID}` : "global"})`);
  } catch (err) {
    console.error("[discord-ts] Failed to register slash commands:", err);
    errorCount++;
    lastError = String(err);
  }
}

// ─── Discord client ───────────────────────────────────────────────────────────

const client = new Client({
  intents: [
    GatewayIntentBits.Guilds,
    GatewayIntentBits.GuildMessages,
    GatewayIntentBits.MessageContent,
    GatewayIntentBits.DirectMessages,
    GatewayIntentBits.GuildVoiceStates,
  ],
  partials: [Partials.Channel],
});

// ─── Helpers ──────────────────────────────────────────────────────────────────

function buildInbound(opts: {
  messageId: string;
  chatJid: string;
  chatName: string | null;
  sender: string;
  senderName: string;
  body: string;
  isGroup: boolean;
}): ChannelInboundMessageV2 {
  return {
    protocol: "2",
    kind: "message",
    type: "message.create",
    id: opts.messageId,
    channelId: CHANNEL_ID,
    instanceId: CHANNEL_INSTANCE_ID,
    chatJid: opts.chatJid,
    chatName: opts.chatName ?? undefined,
    sender: opts.sender,
    senderName: opts.senderName,
    body: { text: opts.body },
    timestamp: new Date().toISOString(),
    isGroup: opts.isGroup,
    replyTo: null,
    assets: [],
  };
}

function shouldRespond(msg: Message): boolean {
  if (msg.author.bot) return false;
  if (msg.mentions.has(client.user!.id)) return true;
  if (TRIGGER_PATTERN && new RegExp(TRIGGER_PATTERN, "i").test(msg.content)) return true;
  // DMs always respond
  if (msg.channel.type === ChannelType.DM) return true;
  return false;
}

// ─── Event: messageCreate ─────────────────────────────────────────────────────

client.on("messageCreate", (msg: Message) => {
  if (!shouldRespond(msg)) return;

  const isDm = msg.channel.type === ChannelType.DM;
  const chatJid = isDm ? dmJid(msg.author.id) : guildChannelJid(msg.channel.id);
  const chatName = isDm
    ? (msg.author.username ?? null)
    : ((msg.channel as TextChannel).name ?? null);

  const inbound = buildInbound({
    messageId: msg.id,
    chatJid,
    chatName,
    sender: msg.author.id,
    senderName: msg.author.displayName ?? msg.author.username,
    body: msg.content,
    isGroup: !isDm,
  });

  try {
    writeInboundMessage(inbound);
    lastMessageAt = new Date().toISOString();
  } catch (err) {
    console.error("[discord-ts] Failed to write inbound message:", err);
    errorCount++;
    lastError = String(err);
  }
});

// ─── Event: interactionCreate (slash commands) ────────────────────────────────

client.on("interactionCreate", async (interaction: Interaction) => {
  if (!interaction.isChatInputCommand()) return;
  const cmd = interaction as ChatInputCommandInteraction;

  const isDm = !cmd.guildId;
  const chatJid = isDm
    ? dmJid(cmd.user.id)
    : guildChannelJid(cmd.channelId ?? cmd.channel!.id);

  const sendSystem = (text: string) => {
    const inbound = buildInbound({
      messageId: `interaction:${cmd.id}`,
      chatJid,
      chatName: null,
      sender: cmd.user.id,
      senderName: cmd.user.displayName ?? cmd.user.username,
      body: text,
      isGroup: !isDm,
    });
    writeInboundMessage(inbound);
    lastMessageAt = new Date().toISOString();
  };

  try {
    if (cmd.commandName === "reset") {
      sendSystem("SYSTEM: reset session");
      await cmd.reply({ content: "Session reset.", ephemeral: true });
    } else if (cmd.commandName === "status") {
      sendSystem("SYSTEM: status");
      await cmd.reply({ content: "Checking status…", ephemeral: true });
    } else if (cmd.commandName === "model") {
      const name = cmd.options.getString("name", true);
      sendSystem(`:model ${name}`);
      await cmd.reply({ content: `Switching to model \`${name}\`…`, ephemeral: true });
    } else if (cmd.commandName === "voice") {
      await handleVoiceCommand(cmd);
    }
  } catch (err) {
    console.error("[discord-ts] Slash command error:", err);
    errorCount++;
    lastError = String(err);
    try {
      if (!cmd.replied) await cmd.reply({ content: "An error occurred.", ephemeral: true });
    } catch {
      // ignore
    }
  }
});

// ─── Voice support ────────────────────────────────────────────────────────────

async function handleVoiceCommand(cmd: ChatInputCommandInteraction): Promise<void> {
  const sub = cmd.options.getSubcommand();
  const guildId = cmd.guildId;

  if (!guildId) {
    await cmd.reply({ content: "Voice commands only work in a server.", ephemeral: true });
    return;
  }

  if (sub === "join") {
    const member = await cmd.guild?.members.fetch(cmd.user.id);
    const voiceState = member?.voice;
    if (!voiceState?.channel) {
      await cmd.reply({ content: "You must be in a voice channel first.", ephemeral: true });
      return;
    }

    const connection = joinVoiceChannel({
      channelId: voiceState.channel.id,
      guildId,
      adapterCreator: cmd.guild!.voiceAdapterCreator as DiscordGatewayAdapterCreator,
      selfDeaf: false,
      selfMute: false,
    });

    try {
      await entersState(connection, VoiceConnectionStatus.Ready, 10_000);
      await cmd.reply({ content: `Joined **${voiceState.channel.name}**.`, ephemeral: false });
    } catch {
      connection.destroy();
      await cmd.reply({ content: "Failed to join voice channel.", ephemeral: true });
    }
  } else if (sub === "leave") {
    const connection = getVoiceConnection(guildId);
    if (connection) {
      connection.destroy();
      await cmd.reply({ content: "Left the voice channel.", ephemeral: false });
    } else {
      await cmd.reply({ content: "Not in a voice channel.", ephemeral: true });
    }
  }
}

// ─── Outbound IPC handler ─────────────────────────────────────────────────────

async function handleOutbound(msg: ChannelOutboundMessage): Promise<void> {
  if (shouldSkipOutbound(msg)) {
    return;
  }

  const parsed = parseJid(msg.chatJid);
  if (!parsed) {
    console.warn(`[discord-ts] Cannot parse JID: ${msg.chatJid}`);
    return;
  }

  try {
    if (msg.protocol === "1") {
      await handleOutboundV1(msg, parsed.id);
    } else {
      await handleOutboundV2(msg, parsed.id);
    }
  } catch (err) {
    console.error(`[discord-ts] Outbound delivery error for ${msg.chatJid}:`, err);
    errorCount++;
    lastError = String(err);
    throw err; // Re-throw so IPC module quarantines the file
  }
}

async function handleOutboundV1(msg: ChannelOutboundMessageV1, channelOrUserId: string): Promise<void> {
  if (msg.type === "send" && msg.body) {
    const ch = await client.channels.fetch(channelOrUserId);
    if (!ch) {
      console.warn(`[discord-ts] Channel/DM not found: ${channelOrUserId}`);
      return;
    }
    if (ch.isTextBased()) {
      const chunks = splitMessage(msg.body, 2000);
      for (const chunk of chunks) {
        await (ch as TextChannel | DMChannel).send(chunk);
      }
    }
    return;
  }

  if (msg.type === "typing" && msg.isTyping !== false) {
    const ch = await client.channels.fetch(channelOrUserId);
    if (ch?.isTextBased()) {
      await (ch as TextChannel | DMChannel).sendTyping();
    }
    return;
  }

  if (msg.type === "reaction" && msg.targetMessageId && msg.emoji) {
    const ch = await client.channels.fetch(channelOrUserId);
    if (!ch?.isTextBased()) {
      return;
    }

    const target = await (ch as TextChannel | DMChannel).messages.fetch(msg.targetMessageId);
    await target.react(msg.emoji);
    return;
  }

  if (msg.type === "progress" && msg.progressKey) {
    const ch = await client.channels.fetch(channelOrUserId);
    if (!ch?.isTextBased()) {
      return;
    }

    const channel = ch as TextChannel | DMChannel;
    const key = progressMapKey(msg.chatJid, msg.progressKey);
    const existingId = progressMessages.get(key);

    if (msg.isCompleted) {
      if (existingId) {
        try {
          const existing = await channel.messages.fetch(existingId);
          await existing.delete();
        } catch {
          // ignore missing progress message
        }
        progressMessages.delete(key);
      }
      return;
    }

    if (!msg.body) {
      return;
    }

    if (existingId) {
      try {
        const existing = await channel.messages.fetch(existingId);
        await existing.edit(msg.body);
        return;
      } catch {
        progressMessages.delete(key);
      }
    }

    const sent = await channel.send(msg.body);
    progressMessages.set(key, sent.id);
  }
}

async function handleOutboundV2(msg: ChannelOutboundEnvelopeV2, channelOrUserId: string): Promise<void> {
  if (msg.type === "message.create") {
    const ch = await client.channels.fetch(channelOrUserId);
    if (!ch?.isTextBased()) {
      return;
    }

    const text = msg.body?.text ?? "";
    const chunks = splitMessage(text, 2000);
    let lastSentId: string | null = null;
    for (const chunk of chunks) {
      const sent = await (ch as TextChannel | DMChannel).send(chunk);
      lastSentId = sent.id;
    }
    writeDeliveryReceipt(msg, "delivered", lastSentId, null);
    return;
  }

  if (msg.type === "typing.set") {
    const ch = await client.channels.fetch(channelOrUserId);
    if (ch?.isTextBased() && msg.typing?.isTyping !== false) {
      await (ch as TextChannel | DMChannel).sendTyping();
    }
    writeDeliveryReceipt(msg, "accepted", null, null);
    return;
  }

  if (msg.type === "message.react" && msg.targetMessageId && msg.emoji) {
    const ch = await client.channels.fetch(channelOrUserId);
    if (!ch?.isTextBased()) {
      return;
    }

    const target = await (ch as TextChannel | DMChannel).messages.fetch(msg.targetMessageId);
    await target.react(msg.emoji);
    writeDeliveryReceipt(msg, "delivered", target.id, null);
    return;
  }

  if ((msg.type === "live.begin" || msg.type === "live.update" || msg.type === "live.end") && msg.live) {
    await handleLiveMessage(msg, channelOrUserId, msg.live);
    return;
  }

  if (msg.type === "asset.publish" && msg.asset) {
    await handleAssetPublish(msg, channelOrUserId);
  }
}

async function handleLiveMessage(msg: ChannelOutboundEnvelopeV2, channelOrUserId: string, live: ChannelLiveActivity): Promise<void> {
  const ch = await client.channels.fetch(channelOrUserId);
  if (!ch?.isTextBased()) {
    return;
  }

  const channel = ch as TextChannel | DMChannel;
  const existingState = liveMessages.get(live.liveId);
  const existingId = existingState?.messageId;
  const startedAtMs = existingState?.startedAtMs ?? Date.now();
  const content = formatLiveContent(live, Date.now() - startedAtMs);

  if (live.state === "completed" || live.state === "cancelled") {
    if (existingState) {
      liveMessages.set(live.liveId, {
        ...existingState,
        channel,
        live,
        startedAtMs,
      });
      await finalizeLiveMessage(live.liveId);
    }
    writeDeliveryReceipt(msg, "completed", existingId ?? null, null);
    return;
  }

  if (!content) {
    writeDeliveryReceipt(msg, "accepted", existingId ?? null, null);
    return;
  }

  if (live.mode === "replace" && existingState) {
    try {
      const existing = await existingState.channel.messages.fetch(existingState.messageId);
      await existing.edit(content);
      liveMessages.set(live.liveId, {
        ...existingState,
        channel,
        live,
        startedAtMs,
      });
      ensureLiveHeartbeat(live.liveId);
      writeDeliveryReceipt(msg, "replaced", existing.id, null);
      return;
    } catch {
      clearLiveMessageState(live.liveId);
    }
  }

  const sent = await channel.send(content);
  if (live.mode === "replace") {
    liveMessages.set(live.liveId, {
      channel,
      messageId: sent.id,
      live,
      startedAtMs,
    });
    ensureLiveHeartbeat(live.liveId);
  }
  writeDeliveryReceipt(msg, "delivered", sent.id, live.mode === "append" ? "append" : null);
}

async function handleAssetPublish(msg: ChannelOutboundEnvelopeV2, channelOrUserId: string): Promise<void> {
  const ch = await client.channels.fetch(channelOrUserId);
  if (!ch?.isTextBased()) {
    return;
  }

  const channel = ch as TextChannel | DMChannel;
  const relativePath = msg.asset?.stagedPath;
  if (!relativePath) {
    throw new Error("Missing staged asset path");
  }

  const stagedPath = path.isAbsolute(relativePath) ? relativePath : resolveIpcPath(relativePath);
  if (!path.resolve(stagedPath).startsWith(path.resolve(IPC_ROOT))) {
    throw new Error(`Refusing to read asset outside IPC root: ${relativePath}`);
  }

  if (!fs.existsSync(stagedPath)) {
    if (msg.fallback?.allowTextOnly) {
      const fallbackText = buildFallbackAssetText(msg);
      const sent = await channel.send(fallbackText);
      writeDeliveryReceipt(msg, "delivered", sent.id, "text-only", "staged asset missing");
      return;
    }

    throw new Error(`Staged asset not found: ${stagedPath}`);
  }

  const attachment = new AttachmentBuilder(stagedPath, {
    name: msg.asset?.name ?? path.basename(stagedPath),
    description: msg.asset?.previewText ?? undefined,
  });

  const sent = await channel.send({
    content: msg.body?.text ?? undefined,
    files: [attachment],
  });
  writeDeliveryReceipt(msg, "delivered", sent.id, null);
}

function buildFallbackAssetText(msg: ChannelOutboundEnvelopeV2): string {
  const assetName = msg.asset?.name ?? "asset";
  const template = msg.fallback?.textTemplate;
  if (template) {
    return template.replace("{name}", assetName);
  }

  return msg.body?.text ?? `Generated file: ${assetName}`;
}

function writeDeliveryReceipt(
  msg: ChannelOutboundEnvelopeV2,
  result: ChannelDeliveryReceipt["result"],
  channelMessageId: string | null,
  fallbackMode: string | null,
  detail?: string | null
): void {
  writeReceipt({
    protocol: "2",
    kind: "receipt",
    type: "delivery.result",
    id: `rcpt-${Date.now()}-${Math.random().toString(36).slice(2, 10)}`,
    channelId: CHANNEL_ID,
    instanceId: CHANNEL_INSTANCE_ID,
    chatJid: msg.chatJid,
    actionId: msg.id,
    result,
    channelMessageId,
    fallbackMode,
    timestamp: new Date().toISOString(),
    detail: detail ?? null,
  });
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

// ─── Client lifecycle ─────────────────────────────────────────────────────────

client.once("ready", async () => {
  setState("connected");
  console.log(`[discord-ts] Logged in as ${client.user?.tag}`);
  await registerSlashCommands();
});

client.on("disconnect" as never, () => {
  setState("reconnecting", "WebSocket disconnected");
  errorCount++;
});

client.on("error", (err: Error) => {
  console.error("[discord-ts] Client error:", err);
  setState("reconnecting", err.message);
  errorCount++;
  lastError = err.message;
});

// ─── Status reporter ──────────────────────────────────────────────────────────

startStatusReporter(
  (): ChannelStatusReport => ({
    protocol: "2",
    channelId: CHANNEL_ID,
    instanceId: CHANNEL_INSTANCE_ID,
    state: connectionState,
    since: stateChangedAt,
    details: null,
    lastMessageAt,
    errorCount,
    lastError,
    kind: "status",
    type: "connection.state",
  }),
  STATUS_INTERVAL_MS
);

// ─── Outbound poller ──────────────────────────────────────────────────────────

startOutboundPoller(handleOutbound, IPC_POLL_INTERVAL_MS);

// ─── Graceful shutdown ────────────────────────────────────────────────────────

async function shutdown(signal: string): Promise<void> {
  console.log(`[discord-ts] Received ${signal}, shutting down…`);
  setState("stopped");
  stopStatusReporter();
  for (const liveId of liveMessages.keys()) {
    clearLiveMessageState(liveId);
  }
  await client.destroy();
  process.exit(0);
}

process.on("SIGTERM", () => void shutdown("SIGTERM"));
process.on("SIGINT", () => void shutdown("SIGINT"));

// ─── Connect ──────────────────────────────────────────────────────────────────

void client.login(BOT_TOKEN);
