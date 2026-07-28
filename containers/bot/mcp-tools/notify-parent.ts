#!/usr/bin/env tsx
/**
 * notify-parent — MCP tool for sub-agent containers.
 *
 * Writes a notify_parent IPC task file. The host delivers the message text as
 * a synthetic inbound message to the parent group, but unlike report-result.ts
 * does NOT clean up this agent's registration afterwards. Use this when a
 * persistent named agent (or a long-running sub-agent) wants to send a
 * progress or completion message while remaining registered.
 *
 * Usage:
 *   notify-parent.ts --message <text> [--session <sessionId>]
 *
 * Required env:
 *   NETBOT_DATA_DIR       — root data directory (volume mount)
 *   NETBOT_GROUP_FOLDER   — current group folder (set by the agent runner)
 */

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

const args = parseArgs(process.argv.slice(2));
const messageText = args["message"];
const session = args["session"];

if (!messageText) {
  console.error("Usage: notify-parent.ts --message <text> [--session <id>]");
  process.exit(1);
}

const dataDir = process.env["NETBOT_DATA_DIR"];
const groupFolder = process.env["NETBOT_GROUP_FOLDER"];

if (!dataDir || !groupFolder) {
  console.error("Missing required env: NETBOT_DATA_DIR, NETBOT_GROUP_FOLDER");
  process.exit(1);
}

const tasksDir = path.join(dataDir, "data", "ipc", groupFolder, "tasks");
fs.mkdirSync(tasksDir, { recursive: true });

const ts = Date.now();
const fileName = `notify_parent_${ts}.json`;
const payload: Record<string, string> = {
  type: "notify_parent",
  resultText: messageText,
};
if (session) payload["resultSessionId"] = session;

const filePath = path.join(tasksDir, fileName);
fs.writeFileSync(filePath, JSON.stringify(payload, null, 2));

console.log(JSON.stringify({ ok: true, taskFile: fileName }));
