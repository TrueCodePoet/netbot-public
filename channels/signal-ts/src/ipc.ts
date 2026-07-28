import fs from "fs";
import path from "path";
import { ChannelInboundMessage, ChannelOutboundMessage, ChannelStatusReport } from "./types.js";

const inboundDir = process.env.NETBOT_IPC_INBOUND ?? "/ipc/inbound";
const outboundDir = process.env.NETBOT_IPC_OUTBOUND ?? "/ipc/outbound";
const statusDir = process.env.NETBOT_IPC_STATUS ?? "/ipc/status";

for (const dir of [inboundDir, outboundDir, statusDir]) {
  fs.mkdirSync(dir, { recursive: true });
}

export function writeInboundMessage(msg: ChannelInboundMessage): void {
  const ts = Date.now();
  const uuid = Math.random().toString(36).slice(2, 14).padEnd(12, "0");
  const fileName = `${ts}-${uuid}.json`;
  const filePath = path.join(inboundDir, fileName);
  const tempPath = filePath + ".tmp";
  fs.writeFileSync(tempPath, JSON.stringify(msg, null, 0), "utf8");
  fs.renameSync(tempPath, filePath);
}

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
        if (msg.protocol !== "1") { quarantine(filePath, "unknown_protocol"); continue; }
        await handler(msg);
        try { fs.unlinkSync(filePath); } catch { /* already deleted */ }
      } catch (err) {
        console.error(`[ipc] outbound handler error for ${file}:`, err);
        quarantine(filePath, "delivery_error");
      }
    }
  }, intervalMs);
}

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
  write();
  statusTimerId = setInterval(write, intervalMs);
}

export function stopStatusReporter(): void {
  if (statusTimerId !== null) {
    clearInterval(statusTimerId);
    statusTimerId = null;
  }
}

function quarantine(filePath: string, reason: string): void {
  try {
    const qDir = path.join(outboundDir, ".quarantine");
    fs.mkdirSync(qDir, { recursive: true });
    const base = path.basename(filePath, ".json");
    fs.renameSync(filePath, path.join(qDir, `${base}.${reason}.json`));
  } catch {
    try { fs.unlinkSync(filePath); } catch { /* ignore */ }
  }
}
