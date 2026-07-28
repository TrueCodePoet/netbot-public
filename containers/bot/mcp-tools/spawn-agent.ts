#!/usr/bin/env tsx
/**
 * spawn-agent — MCP tool for agent containers.
 *
 * Writes a spawn_agent IPC task file that the host picks up on the next
 * watcher cycle. The host creates the sub-agent group, stores an initial
 * message, and queues it for processing.
 *
 * Usage:
 *   spawn-agent.ts --name <agentName> --prompt <initialPrompt> [--session <sessionId>]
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
const name = args["name"];
const prompt = args["prompt"];
const session = args["session"] ?? crypto.randomBytes(4).toString("hex");

if (!name || !prompt) {
  console.error("Usage: spawn-agent.ts --name <name> --prompt <prompt> [--session <id>]");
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
const fileName = `spawn_agent_${name}_${ts}.json`;
const payload = {
  type: "spawn_agent",
  spawnName: name,
  spawnPrompt: prompt,
  spawnSessionId: session,
};

const filePath = path.join(tasksDir, fileName);
fs.writeFileSync(filePath, JSON.stringify(payload, null, 2));

// Emit the synthetic JID and deterministic agent id the host will assign.
const syntheticJid = `${session}-${name}@sub-agent`;
const agentId = `sub-${session}-${name.trim().toLowerCase()}`;
console.log(JSON.stringify({ ok: true, syntheticJid, sessionId: session, subFolder: `sub-${groupFolder}-${name}`, agentId }));
