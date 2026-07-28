import fs from "fs";
import path from "path";
import type { ChannelInboundMessage, ChannelOutboundMessage, ChannelStatusReport } from "./types.js";

const inboundDir = process.env.NETBOT_IPC_INBOUND ?? "/ipc/inbound";
const outboundDir = process.env.NETBOT_IPC_OUTBOUND ?? "/ipc/outbound";
const statusDir = process.env.NETBOT_IPC_STATUS ?? "/ipc/status";

// Ensure directories exist on startup
for (const dir of [inboundDir, outboundDir, statusDir]) {
  fs.mkdirSync(dir, { recursive: true });
}

// ─── Write inbound message ────────────────────────────────────────────────────

export function writeInboundMessage(msg: ChannelInboundMessage): void {
  const ts = Date.now();
  const uuid = Math.random().toString(36).slice(2, 14).padEnd(12, "0");
  const fileName = `${ts}-${uuid}.json`;
  const filePath = path.join(inboundDir, fileName);
  const tempPath = filePath + ".tmp";

  // Atomic write: write to .tmp then rename to avoid partial reads
  fs.writeFileSync(tempPath, JSON.stringify(msg, null, 0), "utf8");
  fs.renameSync(tempPath, filePath);
}

// ─── Poll outbound queue ──────────────────────────────────────────────────────

/** Start polling the outbound directory and call handler for each message. */
export function startOutboundPoller(
  handler: (msg: ChannelOutboundMessage) => Promise<void>,
  intervalMs = 500
): ReturnType<typeof setInterval> {
  return setInterval(async () => {
    let files: string[];
    try {
      files = fs.readdirSync(outboundDir).filter((f) => f.endsWith(".json")).sort();
    } catch {
      return;
    }

    for (const file of files) {
      const filePath = path.join(outboundDir, file);
      try {
        const raw = fs.readFileSync(filePath, "utf8");
        const msg: ChannelOutboundMessage = JSON.parse(raw);

        if (msg.protocol !== "1") {
          quarantine(filePath, "unknown_protocol");
          continue;
        }

        await handler(msg);
        // Delete after successful delivery
        try {
          fs.unlinkSync(filePath);
        } catch {
          // May have already been deleted; ignore
        }
      } catch (err) {
        console.error(`[ipc] outbound handler error for ${file}:`, err);
        quarantine(filePath, "delivery_error");
      }
    }
  }, intervalMs);
}

// ─── Status reporting ─────────────────────────────────────────────────────────

let statusTimerId: ReturnType<typeof setInterval> | null = null;

export function startStatusReporter(
  getReport: () => ChannelStatusReport,
  intervalMs = 30_000
): void {
  const write = () => {
    const report = getReport();
    const statusPath = path.join(statusDir, "current.json");
    const tempPath = statusPath + ".tmp";
    try {
      fs.writeFileSync(tempPath, JSON.stringify(report, null, 2), "utf8");
      fs.renameSync(tempPath, statusPath);
    } catch (err) {
      console.error("[ipc] failed to write status report:", err);
    }
  };

  // Write immediately then on interval
  write();
  statusTimerId = setInterval(write, intervalMs);
}

export function stopStatusReporter(): void {
  if (statusTimerId !== null) {
    clearInterval(statusTimerId);
    statusTimerId = null;
  }
}

// ─── Quarantine ───────────────────────────────────────────────────────────────

function quarantine(filePath: string, reason: string): void {
  try {
    const qDir = path.join(outboundDir, ".quarantine");
    fs.mkdirSync(qDir, { recursive: true });
    const base = path.basename(filePath, ".json");
    const dest = path.join(qDir, `${base}.${reason}.json`);
    fs.renameSync(filePath, dest);
  } catch {
    try {
      fs.unlinkSync(filePath);
    } catch {
      // ignore
    }
  }
}
