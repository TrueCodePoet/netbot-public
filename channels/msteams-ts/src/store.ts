/**
 * Conversation reference store — persists Bot Framework ConversationReferences
 * to disk so that proactive messages can be sent after the process restarts.
 *
 * Stored at $NETBOT_IPC_STATUS/conv-store.json (on the IPC status volume mount).
 * We store one entry per normalized conversation ID. The bot must have received
 * at least one message from a conversation before proactive replies can be sent.
 */

import fs from "fs";
import path from "path";
import type { ConversationReference } from "botbuilder";

const statusDir = process.env.NETBOT_IPC_STATUS ?? "/ipc/status";
const storePath = path.join(statusDir, "conv-store.json");

type StoreData = {
  version: 1;
  refs: Record<string, Partial<ConversationReference>>;
};

function loadStore(): StoreData {
  try {
    const raw = fs.readFileSync(storePath, "utf8");
    return JSON.parse(raw) as StoreData;
  } catch {
    return { version: 1, refs: {} };
  }
}

function saveStore(data: StoreData): void {
  const tmp = storePath + ".tmp";
  fs.writeFileSync(tmp, JSON.stringify(data, null, 2), "utf8");
  fs.renameSync(tmp, storePath);
}

/** Upsert a conversation reference keyed by normalized conversation ID. */
export function upsertRef(conversationId: string, ref: Partial<ConversationReference>): void {
  const data = loadStore();
  data.refs[conversationId] = ref;
  saveStore(data);
}

/** Retrieve a stored conversation reference, or null if never received a message from it. */
export function getRef(conversationId: string): Partial<ConversationReference> | null {
  const data = loadStore();
  return data.refs[conversationId] ?? null;
}
