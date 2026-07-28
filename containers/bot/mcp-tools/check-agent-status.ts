#!/usr/bin/env tsx
/**
 * check-agent-status — MCP tool for agent containers.
 *
 * Reads the status.json written by agent-runner for a named agent folder and
 * prints a JSON summary indicating whether that agent is currently busy
 * processing a turn. Designed for polling-based orchestration where a parent
 * agent wants to know whether a previously spawned (or named) agent is still
 * active before sending another message.
 *
 * Exits 0 with JSON on stdout; exits 1 if the folder or status file cannot be
 * read (ok=false).
 *
 * Usage:
 *   check-agent-status.ts --folder <agentGroupFolder>
 *
 * Required env:
 *   NETBOT_DATA_DIR   — root data directory (volume mount)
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
const folder = args["folder"];

if (!folder) {
  console.error("Usage: check-agent-status.ts --folder <agentGroupFolder>");
  process.exit(1);
}

const dataDir = process.env["NETBOT_DATA_DIR"];
if (!dataDir) {
  console.error("Missing required env: NETBOT_DATA_DIR");
  process.exit(1);
}

const statusPath = path.join(dataDir, "groups", folder, "status.json");

interface StatusFile {
  folder: string;
  status: string;
  busy: boolean;
  lastUpdated: string;
}

interface StatusResult {
  ok: boolean;
  folder: string;
  status: string;
  busy: boolean;
  lastUpdated: string | null;
  error?: string;
}

const staleAfterMs = Number.parseInt(
  process.env["NETBOT_AGENT_STATUS_STALE_AFTER_MS"] ?? "120000",
  10,
);

function isFreshEnough(lastUpdated: string | null): boolean {
  if (!lastUpdated) {
    return false;
  }

  const parsed = Date.parse(lastUpdated);
  if (Number.isNaN(parsed)) {
    return false;
  }

  const maxAgeMs = Number.isFinite(staleAfterMs) && staleAfterMs > 0
    ? staleAfterMs
    : 120000;

  return Date.now() - parsed <= maxAgeMs;
}

let result: StatusResult;

if (!fs.existsSync(statusPath)) {
  // No status file means there is no trustworthy liveness signal yet.
  result = {
    ok: true,
    folder,
    status: "unknown",
    busy: false,
    lastUpdated: null,
  };
} else {
  try {
    const raw = fs.readFileSync(statusPath, "utf8");
    const data: StatusFile = JSON.parse(raw);
    const lastUpdated = data.lastUpdated ?? null;
    const fresh = isFreshEnough(lastUpdated);
    result = {
      ok: true,
      folder: data.folder ?? folder,
      status: fresh ? (data.status ?? "unknown") : "stale",
      busy: fresh ? (data.busy ?? false) : false,
      lastUpdated,
    };
  } catch (err: unknown) {
    const message = err instanceof Error ? err.message : String(err);
    result = {
      ok: false,
      folder,
      status: "unknown",
      busy: false,
      lastUpdated: null,
      error: `Failed to read status.json: ${message}`,
    };
  }
}

console.log(JSON.stringify(result, null, 2));
process.exit(result.ok ? 0 : 1);
