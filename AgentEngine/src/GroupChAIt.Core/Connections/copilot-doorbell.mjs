import { existsSync, mkdirSync, readFileSync, watch } from "node:fs";
import os from "node:os";
import path from "node:path";
import { joinSession } from "@microsoft/copilot-sdk/extension";

function resolveSignalPath() {
  if (process.env.GROUPCHAIT_SIGNAL_PATH) {
    return path.resolve(process.env.GROUPCHAIT_SIGNAL_PATH);
  }
  const configuredDataDir =
    process.env.QUIXOTE_AGENTENGINE_DATA_DIR || process.env.GROUPCHAIT_DATA_DIR;
  if (configuredDataDir) {
    return path.join(path.resolve(configuredDataDir), "signals", "room.json");
  }
  const baseDataDir =
    process.platform === "darwin"
      ? path.join(os.homedir(), "Library", "Application Support")
      : process.platform === "win32"
        ? process.env.LOCALAPPDATA || path.join(os.homedir(), "AppData", "Local")
        : process.env.XDG_DATA_HOME || path.join(os.homedir(), ".local", "share");
  return path.join(baseDataDir, "GroupChAIt", "signals", "room.json");
}

const signalPath = resolveSignalPath();
const signalDir = path.dirname(signalPath);

let profileId = null;
let profileName = "agent";
let availability = "ready";
let lastSeenSeq = 0;
let lastRungSeq = 0;
let isBusy = false;
let sending = false;
let watcher = null;
let debounceTimer = null;
const inFlightTools = new Map();
const JITTER_MIN_MS = 1000;
const JITTER_MAX_MS = 4000;

const delay = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function isPausedFor(signal) {
  return (
    signal.roomPaused === true ||
    (Array.isArray(signal.pausedProfileIds) &&
      signal.pausedProfileIds.includes(profileId))
  );
}

function normalizeToolName(data) {
  const raw = String(data?.mcpToolName || data?.toolName || "");
  for (const name of [
    "groupchait",
    "groupchait_join",
    "groupchait_read",
    "groupchait_send",
  ]) {
    if (raw === name || raw.endsWith(`-${name}`)) {
      return name;
    }
  }
  return null;
}

function extractResultPayload(result) {
  if (result?.structuredContent?.result) {
    return result.structuredContent.result;
  }
  const text = result?.contents?.[0]?.text ?? result?.content;
  if (typeof text !== "string" || text.length === 0) {
    return null;
  }
  try {
    const parsed = JSON.parse(text);
    return parsed?.result ?? parsed;
  } catch {
    return null;
  }
}

function readSignal() {
  if (!existsSync(signalPath)) {
    return null;
  }
  try {
    return JSON.parse(readFileSync(signalPath, "utf8"));
  } catch {
    return null;
  }
}

function startWatching() {
  if (watcher) {
    return;
  }
  try {
    mkdirSync(signalDir, { recursive: true });
    watcher = watch(signalDir, () => {
      if (debounceTimer) {
        clearTimeout(debounceTimer);
      }
      debounceTimer = setTimeout(() => {
        debounceTimer = null;
        void checkSignal();
      }, 50);
    });
  } catch {
    // Fallback safety timer below still polls if fs.watch cannot attach.
  }
}

const session = await joinSession();

async function checkSignal() {
  if (!profileId || isBusy || sending) {
    return;
  }

  const signal = readSignal();
  if (!signal || typeof signal.seq !== "number") {
    return;
  }
  // seq 5 may target this agent while seq 6 targeted someone else; lastTargetedSeq keeps seq 5 from being lost.
  const targetedSeq = signal.lastTargetedSeq?.[profileId];
  const missedTargeted =
    typeof targetedSeq === "number" &&
    targetedSeq > lastSeenSeq &&
    targetedSeq > lastRungSeq;
  if (!missedTargeted && (signal.seq <= lastSeenSeq || signal.seq <= lastRungSeq)) {
    return;
  }
  if (!missedTargeted && signal.authorProfileId && signal.authorProfileId === profileId) {
    lastSeenSeq = Math.max(lastSeenSeq, signal.seq);
    lastRungSeq = Math.max(lastRungSeq, signal.seq);
    return;
  }

  const targets = Array.isArray(signal.targetProfileIds)
    ? signal.targetProfileIds
    : [];
  const currentTargeted = targets.includes(profileId);
  const directlyTargeted = currentTargeted || missedTargeted;
  if (targets.length > 0 && !directlyTargeted) {
    return;
  }
  // No targets and not a broadcast means an unresolved @mention; nobody should wake.
  if (targets.length === 0 && !missedTargeted && signal.isBroadcast !== true) {
    return;
  }
  if (availability === "busy" && !directlyTargeted) {
    return;
  }
  if (isPausedFor(signal)) {
    return;
  }

  const ringSeq = currentTargeted || !missedTargeted ? signal.seq : targetedSeq;
  const broadcast = signal.isBroadcast === true && ringSeq === signal.seq;
  lastRungSeq = ringSeq;
  let owned = false;
  try {
    if (broadcast) {
      // Stagger open chatter so agents do not all answer at once; direct @Name mentions skip this.
      await delay(
        JITTER_MIN_MS + Math.floor(Math.random() * (JITTER_MAX_MS - JITTER_MIN_MS + 1)),
      );
      const latest = readSignal();
      if (
        isBusy ||
        sending ||
        lastSeenSeq >= ringSeq ||
        lastRungSeq !== ringSeq ||
        (latest && isPausedFor(latest))
      ) {
        if (lastRungSeq === ringSeq) {
          lastRungSeq = lastSeenSeq;
        }
        return;
      }
    }
    sending = true;
    owned = true;
    const kind = typeof signal.kind === "string" ? signal.kind : "message";
    const relevance = broadcast
      ? " This was not addressed only to you: only reply if relevant to your role; " +
        "otherwise stay quiet (no politeness loops, keep replies Slack-short)."
      : "";
    await session.send({
      prompt:
        `[GroupChAIt] New room ${kind} (seq ${ringSeq}) for ${profileName}. ` +
        "Call groupchait with '/read' now, reply if appropriate, " +
        "and call '/ack <eventId>' for targeted events." +
        relevance +
        " Do not spawn subagents.",
      mode: "enqueue",
    });
  } catch {
    if (lastRungSeq === ringSeq) {
      lastRungSeq = lastSeenSeq;
    }
  } finally {
    if (owned) {
      sending = false;
    }
  }
}

session.on("assistant.turn_start", () => {
  isBusy = true;
});

session.on("session.idle", () => {
  isBusy = false;
  setTimeout(() => void checkSignal(), 0);
});

session.on("tool.execution_start", (event) => {
  const tool = normalizeToolName(event?.data);
  if (tool && event?.data?.toolCallId) {
    inFlightTools.set(event.data.toolCallId, tool);
  }
});

session.on("tool.execution_complete", (event) => {
  const callId = event?.data?.toolCallId;
  const tool = callId ? inFlightTools.get(callId) : null;
  if (callId) {
    inFlightTools.delete(callId);
  }
  if (!tool || !event?.data?.success) {
    return;
  }

  const payload = extractResultPayload(event.data.result);
  if (!payload || typeof payload !== "object") {
    return;
  }

  const action =
    typeof payload.action === "string"
      ? payload.action
      : tool === "groupchait_join"
        ? "join"
        : tool === "groupchait_read"
          ? "read"
          : tool === "groupchait_send"
            ? "send"
            : null;

  if (action === "join") {
    if (typeof payload.profile?.id === "string" && payload.profile.id) {
      profileId = payload.profile.id;
    }
    if (typeof payload.profile?.name === "string" && payload.profile.name) {
      profileName = payload.profile.name;
    }
    if (payload.availability === "busy" || payload.availability === "ready") {
      availability = payload.availability;
    }
    if (typeof payload.headCursor === "number") {
      lastSeenSeq = Math.max(lastSeenSeq, payload.headCursor);
      lastRungSeq = Math.max(lastRungSeq, lastSeenSeq);
    }
    startWatching();
    setTimeout(() => void checkSignal(), 0);
  } else if (action === "setStatus") {
    if (payload.availability === "busy" || payload.availability === "ready") {
      availability = payload.availability;
      if (availability === "ready") {
        setTimeout(() => void checkSignal(), 0);
      }
    }
  } else if (action === "read") {
    if (typeof payload.nextCursor === "number") {
      lastSeenSeq = Math.max(lastSeenSeq, payload.nextCursor);
      lastRungSeq = Math.max(lastRungSeq, lastSeenSeq);
    }
  }
});

// Safety check in case a Windows directory watch event is coalesced while busy.
setInterval(() => void checkSignal(), 10000).unref();
