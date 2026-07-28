#!/usr/bin/env tsx

import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";

function parseArgs(args: string[]): Record<string, string> {
  const result: Record<string, string> = {};
  for (let i = 0; i < args.length; i++) {
    if (args[i].startsWith("--") && i + 1 < args.length) {
      result[args[i].slice(2)] = args[++i];
    }
  }

  return result;
}

function resolveChannelId(jid: string | undefined): string | null {
  if (!jid || !jid.includes("@")) {
    return null;
  }

  const suffix = jid.slice(jid.indexOf("@") + 1).trim().toLowerCase();
  if (!suffix) {
    return null;
  }

  const dotIndex = suffix.indexOf(".");
  return dotIndex >= 0 ? suffix.slice(0, dotIndex) : suffix;
}

function isSyntheticRuntimeJid(jid: string | undefined): boolean {
  if (!jid) {
    return true;
  }

  const normalized = jid.trim().toLowerCase();
  return normalized.startsWith("control-session:") || normalized.endsWith("@sub-agent");
}

function resolveImplicitTargetJid(
  currentChatJid: string | undefined,
  primaryGroupJid: string | undefined,
): string | undefined {
  if (currentChatJid && !isSyntheticRuntimeJid(currentChatJid)) {
    return currentChatJid;
  }

  return primaryGroupJid;
}

const args = parseArgs(process.argv.slice(2));
const prompt = args["prompt"];
const scheduleType = args["type"];
const scheduleValue = args["value"];
const contextMode = args["context-mode"] === "group" ? "group" : "isolated";

if (!prompt || !scheduleType || !scheduleValue) {
  console.error("Usage: schedule-task.ts --prompt <prompt> --type <once|interval|cron> --value <scheduleValue> [--target-jid <jid>] [--context-mode <isolated|group>]");
  process.exit(1);
}

const dataDir = process.env["NETBOT_DATA_DIR"];
const groupFolder = process.env["NETBOT_GROUP_FOLDER"];
const currentChatJid = process.env["NETBOT_RUNTIME_CHAT_JID"] || undefined;
const primaryGroupJid = process.env["NETBOT_RUNTIME_PRIMARY_JID"] || undefined;
const defaultTargetJid = process.env["NETBOT_AGENT_DEFAULT_TARGET_JID"] || undefined;
const targetJid = args["target-jid"] || defaultTargetJid || resolveImplicitTargetJid(currentChatJid, primaryGroupJid);
const allowCrossChannel = (process.env["NETBOT_AGENT_ALLOW_CROSS_CHANNEL"] || "false").toLowerCase() === "true";
const allowedChannels = (process.env["NETBOT_AGENT_ALLOWED_CHANNELS"] || "")
  .split(",")
  .map(value => value.trim())
  .filter(Boolean);

if (!dataDir || !groupFolder) {
  console.error("Missing required env: NETBOT_DATA_DIR, NETBOT_GROUP_FOLDER");
  process.exit(1);
}

if (!targetJid) {
  console.error("No target JID is available. Provide --target-jid or configure a default target JID for this agent.");
  process.exit(1);
}

const currentChannelId = resolveChannelId(isSyntheticRuntimeJid(currentChatJid) ? primaryGroupJid : currentChatJid);
const targetChannelId = resolveChannelId(targetJid);

if (allowedChannels.length > 0 && targetChannelId && !allowedChannels.some(value => value.toLowerCase() === targetChannelId)) {
  console.error(`Target channel '${targetChannelId}' is not allowed for this agent.`);
  process.exit(1);
}

if (!allowCrossChannel && currentChannelId && targetChannelId && currentChannelId !== targetChannelId) {
  console.error(`Cross-channel scheduling is disabled for this agent. Current=${currentChannelId}, target=${targetChannelId}.`);
  process.exit(1);
}

const tasksDir = path.join(dataDir, "data", "ipc", groupFolder, "tasks");
fs.mkdirSync(tasksDir, { recursive: true });

const fileName = `schedule_task_${Date.now()}_${crypto.randomBytes(4).toString("hex")}.json`;
const payload = {
  type: "schedule_task",
  prompt,
  scheduleType,
  scheduleValue,
  contextMode,
  targetJid,
};

fs.writeFileSync(path.join(tasksDir, fileName), JSON.stringify(payload, null, 2));
console.log(JSON.stringify({ ok: true, groupFolder, targetJid, scheduleType, scheduleValue, contextMode, fileName }));