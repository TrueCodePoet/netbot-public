#!/usr/bin/env tsx
/**
 * write-file — workspace IO tool for agent containers.
 *
 * Writes content to a file in the current group's workspace folder.
 * The path is sandboxed to groups/{NETBOT_GROUP_FOLDER}/ to prevent
 * directory traversal.  Parent directories are created if needed.
 *
 * This is the netbot equivalent of OpenClaw's createWriteTool from
 * @mariozechner/pi-coding-agent — agents can persist notes, update
 * MEMORY.md, create skill definitions on the fly, etc.
 *
 * Usage:
 *   write-file.ts --path <relative-path> --content <text>
 *   write-file.ts --path <relative-path>   # read content from stdin
 *
 * Required env:
 *   NETBOT_DATA_DIR       — root data directory (volume mount)
 *   NETBOT_GROUP_FOLDER   — current group folder (set by the agent runner)
 *
 * Output JSON:
 *   { ok: true,  path: string, size: number }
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

async function readStdin(): Promise<string> {
  return new Promise((resolve) => {
    const chunks: Buffer[] = [];
    process.stdin.on("data", (c: Buffer) => chunks.push(c));
    process.stdin.on("end", () => resolve(Buffer.concat(chunks).toString("utf8")));
  });
}

const args = parseArgs(process.argv.slice(2));
const relativePath = args["path"];

if (!relativePath) {
  console.error("Usage: write-file.ts --path <relative-path> [--content <text>]");
  process.exit(1);
}

// Content may come from --content arg or stdin.
const content = "content" in args ? args["content"] : await readStdin();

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

// Reject writes to directories.
if (fs.existsSync(target) && fs.statSync(target).isDirectory()) {
  console.log(JSON.stringify({ ok: false, path: relativePath, error: `Target is a directory: ${relativePath}` }));
  process.exit(0);
}

try {
  fs.mkdirSync(path.dirname(target), { recursive: true });
  fs.writeFileSync(target, content, "utf8");
  console.log(JSON.stringify({ ok: true, path: relativePath, size: content.length }));
} catch (err: unknown) {
  const message = err instanceof Error ? err.message : String(err);
  console.log(JSON.stringify({ ok: false, path: relativePath, error: message }));
}
