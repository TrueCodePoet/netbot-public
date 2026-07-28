#!/usr/bin/env tsx
/**
 * report-result — MCP tool for sub-agent containers.
 *
 * Writes a report_result IPC task file. The host delivers the result text as
 * a synthetic inbound message to the parent group, then cleans up this
 * ephemeral sub-agent registration.
 *
 * Usage:
 *   report-result.ts --result <resultText> [--session <sessionId>]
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
const resultText = args["result"];
const session = args["session"];

if (!resultText) {
  console.error("Usage: report-result.ts --result <resultText> [--session <id>]");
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
const fileName = `report_result_${ts}.json`;
const payload: Record<string, string> = {
  type: "report_result",
  resultText,
};
if (session) payload["resultSessionId"] = session;

const filePath = path.join(tasksDir, fileName);
fs.writeFileSync(filePath, JSON.stringify(payload, null, 2));

console.log(JSON.stringify({ ok: true, groupFolder }));
