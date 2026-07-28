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

const args = parseArgs(process.argv.slice(2));
const taskId = args["task-id"];
const dataDir = process.env["NETBOT_DATA_DIR"];
const groupFolder = process.env["NETBOT_GROUP_FOLDER"];

if (!taskId) {
  console.error("Usage: resume-task.ts --task-id <taskId>");
  process.exit(1);
}

if (!dataDir || !groupFolder) {
  console.error("Missing required env: NETBOT_DATA_DIR, NETBOT_GROUP_FOLDER");
  process.exit(1);
}

const tasksDir = path.join(dataDir, "data", "ipc", groupFolder, "tasks");
fs.mkdirSync(tasksDir, { recursive: true });
const fileName = `resume_task_${Date.now()}_${crypto.randomBytes(4).toString("hex")}.json`;
fs.writeFileSync(path.join(tasksDir, fileName), JSON.stringify({ type: "resume_task", taskId }, null, 2));
console.log(JSON.stringify({ ok: true, taskId, fileName }));