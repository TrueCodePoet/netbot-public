#!/usr/bin/env tsx
/**
 * list-dir — workspace IO tool for agent containers.
 *
 * Lists files and directories within the current group's workspace folder.
 * The path is sandboxed to groups/{NETBOT_GROUP_FOLDER}/ to prevent
 * directory traversal.
 *
 * This is the netbot equivalent of OpenClaw's directory listing capability —
 * agents can discover what workspace files exist (RULES.md, DECISION_OS.md,
 * custom skills, etc.) before deciding which ones to read.
 *
 * Usage:
 *   list-dir.ts [--path <relative-dir>]   # defaults to workspace root "."
 *
 * Required env:
 *   NETBOT_DATA_DIR       — root data directory (volume mount)
 *   NETBOT_GROUP_FOLDER   — current group folder (set by the agent runner)
 *
 * Output JSON:
 *   {
 *     ok: true,
 *     path: string,
 *     entries: Array<{ name: string; type: "file" | "directory"; size?: number }>
 *   }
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
const relativePath = args["path"] ?? ".";

const dataDir = process.env["NETBOT_DATA_DIR"];
const groupFolder = process.env["NETBOT_GROUP_FOLDER"];

if (!dataDir || !groupFolder) {
  console.log(JSON.stringify({ ok: false, path: relativePath, error: "Missing required env: NETBOT_DATA_DIR, NETBOT_GROUP_FOLDER" }));
  process.exit(1);
}

// Sandbox root: groups/{groupFolder}/.
const sandboxRoot = path.resolve(path.join(dataDir, "groups", groupFolder));

// Resolve the target directory within the sandbox.
const target = path.resolve(path.join(sandboxRoot, relativePath));
if (!target.startsWith(sandboxRoot + path.sep) && target !== sandboxRoot) {
  console.log(JSON.stringify({ ok: false, path: relativePath, error: "Path is outside the workspace sandbox." }));
  process.exit(0);
}

if (!fs.existsSync(target)) {
  console.log(JSON.stringify({ ok: false, path: relativePath, error: `Directory not found: ${relativePath}` }));
  process.exit(0);
}

if (!fs.statSync(target).isDirectory()) {
  console.log(JSON.stringify({ ok: false, path: relativePath, error: `Not a directory: ${relativePath}` }));
  process.exit(0);
}

try {
  const names = fs.readdirSync(target).sort();
  const entries = names
    .filter((n) => !n.startsWith("."))   // skip hidden files
    .map((name) => {
      const fullPath = path.join(target, name);
      try {
        const stat = fs.statSync(fullPath);
        if (stat.isDirectory()) {
          return { name, type: "directory" as const };
        }
        return { name, type: "file" as const, size: stat.size };
      } catch {
        return { name, type: "file" as const };
      }
    });
  console.log(JSON.stringify({ ok: true, path: relativePath, entries }));
} catch (err: unknown) {
  const message = err instanceof Error ? err.message : String(err);
  console.log(JSON.stringify({ ok: false, path: relativePath, error: message }));
}
