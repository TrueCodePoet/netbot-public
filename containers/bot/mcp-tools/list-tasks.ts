#!/usr/bin/env tsx

import { spawnSync } from "node:child_process";

const groupFolder = process.env["NETBOT_GROUP_FOLDER"];
const dbPath = "/workspace/store/messages.db";

if (!groupFolder) {
  console.error("Missing required env: NETBOT_GROUP_FOLDER");
  process.exit(1);
}

const pythonScript = `
import json, sqlite3, sys

db_path = sys.argv[1]
group_folder = sys.argv[2]
connection = sqlite3.connect(db_path)
connection.row_factory = sqlite3.Row

if group_folder == "main":
    rows = connection.execute(
        "SELECT id, group_folder, chat_jid, prompt, schedule_type, schedule_value, status, next_run FROM scheduled_tasks ORDER BY created_at DESC"
    ).fetchall()
else:
    rows = connection.execute(
        "SELECT id, group_folder, chat_jid, prompt, schedule_type, schedule_value, status, next_run FROM scheduled_tasks WHERE group_folder = ? ORDER BY created_at DESC",
        (group_folder,),
    ).fetchall()

print(json.dumps({
    "ok": True,
    "groupFolder": group_folder,
    "tasks": [dict(row) for row in rows],
}))
`;

const result = spawnSync("python3", ["-c", pythonScript, dbPath, groupFolder], {
  encoding: "utf8",
  stdio: ["ignore", "pipe", "pipe"],
});

if ((result.status ?? 1) !== 0) {
  console.error(result.stderr || "Failed to list tasks.");
  process.exit(result.status ?? 1);
}

process.stdout.write(result.stdout.trimEnd() + "\n");