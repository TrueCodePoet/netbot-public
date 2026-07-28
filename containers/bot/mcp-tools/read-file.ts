#!/usr/bin/env tsx
/**
 * read-file — workspace IO tool for agent containers.
 *
 * Reads a file from the current group's workspace folder and writes its
 * content (or an error) to stdout as JSON.  The path is sandboxed to
 * groups/{NETBOT_GROUP_FOLDER}/ to prevent directory traversal.
 *
 * This is the netbot equivalent of OpenClaw's createReadTool from
 * @mariozechner/pi-coding-agent — it lets the agent read additional
 * workspace files (RULES.md, DECISION_OS.md, PROMPTS.md, etc.) when
 * BOOTSTRAP.md or SOUL.md instructs it to do so.
 *
 * Usage:
 *   read-file.ts --path <relative-path>
 *
 * Required env:
 *   NETBOT_DATA_DIR       — root data directory (volume mount)
 *   NETBOT_GROUP_FOLDER   — current group folder (set by the agent runner)
 *
 * Output JSON:
 *   { ok: true,  path: string, content: string, size: number }
 *   { ok: false, path: string, error: string }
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
const relativePath = args["path"];

if (!relativePath) {
  console.error("Usage: read-file.ts --path <relative-path>");
  process.exit(1);
}

const dataDir = process.env["NETBOT_DATA_DIR"];
const groupFolder = process.env["NETBOT_GROUP_FOLDER"];

if (!dataDir || !groupFolder) {
  console.log(JSON.stringify({ ok: false, path: relativePath, error: "Missing required env: NETBOT_DATA_DIR, NETBOT_GROUP_FOLDER" }));
  process.exit(1);
}

// Sandbox root: groups/{groupFolder}/ (agent cannot escape above this).
const sandboxRoot = path.resolve(path.join(dataDir, "groups", groupFolder));

// Resolve the target and ensure it stays within the sandbox.
const target = path.resolve(path.join(sandboxRoot, relativePath));
if (!target.startsWith(sandboxRoot + path.sep) && target !== sandboxRoot) {
  console.log(JSON.stringify({ ok: false, path: relativePath, error: "Path is outside the workspace sandbox." }));
  process.exit(0);
}

if (!fs.existsSync(target)) {
  console.log(JSON.stringify({ ok: false, path: relativePath, error: `File not found: ${relativePath}` }));
  process.exit(0);
}

try {
  const stat = fs.statSync(target);
  if (!stat.isFile()) {
    console.log(JSON.stringify({ ok: false, path: relativePath, error: `Not a file: ${relativePath}` }));
    process.exit(0);
  }
  const content = fs.readFileSync(target, "utf8");
  console.log(JSON.stringify({ ok: true, path: relativePath, content, size: content.length }));
} catch (err: unknown) {
  const message = err instanceof Error ? err.message : String(err);
  console.log(JSON.stringify({ ok: false, path: relativePath, error: message }));
}
