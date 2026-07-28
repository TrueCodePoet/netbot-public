#!/usr/bin/env tsx
/**
 * send-to-agent — MCP tool for agent containers.
 *
 * Writes a send_to_agent IPC task file into the current group's task queue.
 * The host picks it up on the next watcher cycle, finds the target sub-agent
 * by folder name, and injects the message as a synthetic inbound turn so the
 * target agent processes it on the next orchestrator tick.
 *
 * Important: delivery is one-way. This tool does not create an automatic reply
 * channel back to the sender for named persistent agents. If you need a result
 * in the current conversation, establish a separate return path instead of
 * promising that the platform will relay it automatically.
 *
 * Usage:
 *   send-to-agent.ts --agent <targetAgentId> --text <messageText>
 *   send-to-agent.ts --to <targetGroupFolder> --text <messageText>
 *
 * Required env:
 *   NETBOT_DATA_DIR       — root data directory (volume mount)
 *   NETBOT_GROUP_FOLDER   — current group folder (set by the agent runner)
 */

import fs from "node:fs";
import path from "node:path";
import crypto from "node:crypto";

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
const targetAgentId = args["agent"];
const targetFolder = args["to"];
const text = args["text"];

if ((!targetAgentId && !targetFolder) || !text) {
  console.error("Usage: send-to-agent.ts --agent <targetAgentId> --text <text>");
  process.exit(1);
}

const dataDir = process.env["NETBOT_DATA_DIR"];
const groupFolder = process.env["NETBOT_GROUP_FOLDER"];

if (!dataDir || !groupFolder) {
  console.error("Missing required env: NETBOT_DATA_DIR, NETBOT_GROUP_FOLDER");
  process.exit(1);
}

// Write a send_to_agent task into the SOURCE group's task queue.
// The IPC processor resolves the target folder name to a JID and injects
// the text as a synthetic inbound message to that sub-agent.
const tasksDir = path.join(dataDir, "data", "ipc", groupFolder, "tasks");
fs.mkdirSync(tasksDir, { recursive: true });

const ts = Date.now();
const id = crypto.randomBytes(4).toString("hex");
const fileName = `send_to_agent_${targetFolder}_${ts}_${id}.json`;
const payload = {
  type: "send_to_agent",
  targetAgentId: targetAgentId || undefined,
  // Backward-compatible fallback for older hosts.
  spawnName: targetFolder || undefined,
  spawnPrompt: text,
};

const filePath = path.join(tasksDir, fileName);
fs.writeFileSync(filePath, JSON.stringify(payload, null, 2));

console.log(JSON.stringify({
  ok: true,
  targetAgentId: targetAgentId || null,
  targetFolder: targetFolder || null,
  sourceFolder: groupFolder,
  replyContract: "one-way-delivery",
  note: "send_to_agent injects work into the target agent queue but does not automatically relay replies for named agents",
}));
