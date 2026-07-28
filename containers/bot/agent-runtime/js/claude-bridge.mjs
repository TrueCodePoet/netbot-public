import { spawn } from "node:child_process";
import process from "node:process";
import { createSdkMcpServer, query, tool } from "@anthropic-ai/claude-agent-sdk";
import { z } from "zod";

async function main() {
  const mode = process.argv[2] ?? "turn";
  if (mode !== "turn") {
    writeEnvelope({ kind: "result", succeeded: false, error: `Unsupported mode '${mode}'.` });
    process.exitCode = 1;
    return;
  }

  const request = JSON.parse(await readStdin());
  const prompt = request.prompt ?? request.Prompt ?? "";
  const systemPrompt = request.systemPrompt ?? request.SystemPrompt ?? undefined;
  const requestedSessionId = request.sessionId ?? request.SessionId ?? undefined;
  const allowedBuiltInTools = resolveBuiltInTools();
  const mcpTools = buildNetbotTools();
  const mcpServers = mcpTools.length === 0
    ? undefined
    : {
        netbot: createSdkMcpServer({
          name: "netbot",
          version: "1.0.0",
          tools: mcpTools,
        }),
      };

  const allowedTools = [
    ...allowedBuiltInTools,
    ...mcpTools.map(definition => `mcp__netbot__${definition.name}`),
  ];

  let sessionId = requestedSessionId;
  const options = {
    cwd: process.env.NETBOT_DATA_DIR ?? "/workspace",
    resume: sessionId,
    model: process.env.ANTHROPIC_MODEL || process.env.COPILOT_MODEL || undefined,
    systemPrompt,
    tools: allowedBuiltInTools,
    allowedTools,
    permissionMode: "dontAsk",
    persistSession: true,
    settingSources: [],
    mcpServers,
    includePartialMessages: false,
    env: {
      ...process.env,
      CLAUDE_AGENT_SDK_CLIENT_APP: "netbot",
    },
    thinking: resolveThinking(process.env.NETBOT_RUNTIME_REASONING_EFFORT),
    canUseTool: async toolName => {
      if (allowedTools.includes(toolName)) {
        return { behavior: "allow" };
      }

      return {
        behavior: "deny",
        message: `Tool '${toolName}' is not allowed for this agent.`,
      };
    },
    stderr: data => {
      if (data && data.trim()) {
        process.stderr.write(data);
      }
    },
  };

  try {
    const runner = query({ prompt, options });

    for (;;) {
      const { value: message, done } = await runner.next();
      if (done) {
        break;
      }

      if (message?.session_id) {
        sessionId = message.session_id;
      }

      handleSdkMessage(message, sessionId);

      if (message?.type === "result") {
        const succeeded = message.subtype === "success" && !message.is_error;
        const errorText = succeeded
          ? null
          : Array.isArray(message.errors) && message.errors.length > 0
            ? message.errors.join(" ")
            : typeof message.result === "string" && message.result.trim().length > 0
              ? message.result
              : `Claude runtime ended with subtype '${message.subtype}'.`;

        writeEnvelope({
          kind: "result",
          succeeded,
          result: typeof message.result === "string" ? message.result : null,
          newSessionId: message.session_id || sessionId || null,
          error: errorText,
        });
        return;
      }
    }

    writeEnvelope({
      kind: "result",
      succeeded: false,
      newSessionId: sessionId || null,
      error: "Claude runtime completed without emitting a result message.",
    });
    process.exitCode = 1;
  } catch (error) {
    writeEnvelope({
      kind: "result",
      succeeded: false,
      newSessionId: sessionId || null,
      error: describeError(error),
    });
    process.exitCode = 1;
  }
}

function resolveBuiltInTools() {
  const tools = [];
  if (isEnabled("NETBOT_RUNTIME_ALLOW_SHELL", true)) {
    tools.push("Bash");
  }

  if (isEnabled("NETBOT_RUNTIME_ALLOW_READ", true)) {
    tools.push("Read", "Glob", "Grep");
  }

  if (isEnabled("NETBOT_RUNTIME_ALLOW_WRITE", true)) {
    tools.push("Edit", "Write", "NotebookEdit");
  }

  if (isEnabled("NETBOT_RUNTIME_ALLOW_URL", true)) {
    tools.push("WebFetch", "WebSearch");
  }

  return [...new Set(tools)];
}

function buildNetbotTools() {
  if (!isEnabled("NETBOT_RUNTIME_ALLOW_CUSTOM_TOOLS", true)) {
    return [];
  }

  const allowed = new Set(
    (process.env.NETBOT_AGENT_ALLOWED_TOOLS || "")
      .split(",")
      .map(value => value.trim().toLowerCase())
      .filter(Boolean),
  );

  const selected = TOOL_DEFINITIONS.filter(definition => allowed.size === 0 || allowed.has(definition.name));
  return selected.map(definition => tool(
    definition.name,
    definition.description,
    definition.schema,
    async args => runNetbotTool(definition, args),
  ));
}

async function runNetbotTool(definition, args) {
  const scriptPath = `${process.env.NETBOT_AGENT_TOOLS_DIR || "/opt/netbot-agent-tools-all"}/${definition.file}`;
  const commandArgs = [scriptPath, ...definition.toArgs(args)];
  const result = await runProcess("tsx", commandArgs);
  return result.code === 0
    ? { content: [{ type: "text", text: result.stdout || "{}" }] }
    : { content: [{ type: "text", text: result.stderr || result.stdout || `Tool ${definition.name} failed.` }], isError: true };
}

function handleSdkMessage(message, sessionId) {
  if (!message || typeof message !== "object") {
    return;
  }

  if (message.type === "assistant" && Array.isArray(message.message?.content)) {
    for (const block of message.message.content) {
      if (block?.type === "text" && typeof block.text === "string" && block.text.trim()) {
        writeEnvelope({ kind: "event", eventType: "text", text: block.text, sessionId, occurredAt: new Date().toISOString() });
      }

      if ((block?.type === "thinking" || block?.type === "redacted_thinking") && typeof block.thinking === "string" && block.thinking.trim()) {
        writeEnvelope({ kind: "event", eventType: "reasoning", text: block.thinking, sessionId, occurredAt: new Date().toISOString() });
      }

      if (block?.type === "tool_use" && typeof block.name === "string") {
        writeEnvelope({ kind: "event", eventType: "tool_start", text: block.name, sessionId, occurredAt: new Date().toISOString() });
      }
    }
    return;
  }

  if (message.type === "tool_progress" && typeof message.tool_name === "string") {
    writeEnvelope({ kind: "event", eventType: "tool_start", text: message.tool_name, sessionId, occurredAt: new Date().toISOString() });
  }
}

function resolveThinking(value) {
  const normalized = String(value || "").trim().toLowerCase();
  switch (normalized) {
    case "low":
      return { type: "enabled", budgetTokens: 2048 };
    case "medium":
      return { type: "enabled", budgetTokens: 8192 };
    case "high":
      return { type: "enabled", budgetTokens: 16384 };
    default:
      return { type: "adaptive" };
  }
}

function isEnabled(name, defaultValue) {
  const value = process.env[name];
  if (value === undefined || value === null || value === "") {
    return defaultValue;
  }

  return ["1", "true", "yes", "on"].includes(String(value).trim().toLowerCase());
}

function writeEnvelope(value) {
  process.stdout.write(`${JSON.stringify(value)}\n`);
}

function describeError(error) {
  if (error instanceof Error) {
    return error.message;
  }

  return String(error);
}

function readStdin() {
  return new Promise((resolve, reject) => {
    let data = "";
    process.stdin.setEncoding("utf8");
    process.stdin.on("data", chunk => {
      data += chunk;
    });
    process.stdin.on("end", () => resolve(data));
    process.stdin.on("error", reject);
  });
}

function runProcess(command, args) {
  return new Promise((resolve, reject) => {
    const child = spawn(command, args, {
      cwd: process.env.NETBOT_DATA_DIR ?? "/workspace",
      env: process.env,
      stdio: ["ignore", "pipe", "pipe"],
    });

    let stdout = "";
    let stderr = "";
    child.stdout.on("data", chunk => {
      stdout += chunk.toString();
    });
    child.stderr.on("data", chunk => {
      stderr += chunk.toString();
    });
    child.on("error", reject);
    child.on("close", code => resolve({ code: code ?? 1, stdout: stdout.trim(), stderr: stderr.trim() }));
  });
}

const TOOL_DEFINITIONS = [
  {
    name: "spawn_agent",
    file: "spawn-agent.ts",
    description: "Create a background sub-agent for parallel work.",
    schema: { name: z.string().min(1), prompt: z.string().min(1), session: z.string().optional() },
    toArgs: args => ["--name", args.name, "--prompt", args.prompt, ...(args.session ? ["--session", args.session] : [])],
  },
  {
    name: "send_to_agent",
    file: "send-to-agent.ts",
    description: "Send follow-up work to an existing agent.",
    schema: { to: z.string().min(1), text: z.string().min(1) },
    toArgs: args => ["--to", args.to, "--text", args.text],
  },
  {
    name: "check_agent_status",
    file: "check-agent-status.ts",
    description: "Inspect whether another agent is running or idle.",
    schema: { folder: z.string().min(1) },
    toArgs: args => ["--folder", args.folder],
  },
  {
    name: "report_result",
    file: "report-result.ts",
    description: "Return a final result from an ephemeral sub-agent to its parent.",
    schema: { result: z.string().min(1), session: z.string().optional() },
    toArgs: args => ["--result", args.result, ...(args.session ? ["--session", args.session] : [])],
  },
  {
    name: "notify_parent",
    file: "notify-parent.ts",
    description: "Send a non-terminal progress update to the parent agent.",
    schema: { message: z.string().min(1), session: z.string().optional() },
    toArgs: args => ["--message", args.message, ...(args.session ? ["--session", args.session] : [])],
  },
  {
    name: "schedule_task",
    file: "schedule-task.ts",
    description: "Create a one-time, interval, or cron task for later execution.",
    schema: {
      prompt: z.string().min(1),
      type: z.enum(["once", "interval", "cron"]),
      value: z.string().min(1),
      target_jid: z.string().optional(),
      context_mode: z.enum(["isolated", "group"]).optional(),
    },
    toArgs: args => [
      "--prompt", args.prompt,
      "--type", args.type,
      "--value", args.value,
      ...(args.target_jid ? ["--target-jid", args.target_jid] : []),
      ...(args.context_mode ? ["--context-mode", args.context_mode] : []),
    ],
  },
  {
    name: "list_tasks",
    file: "list-tasks.ts",
    description: "List scheduled tasks visible to this agent.",
    schema: {},
    toArgs: () => [],
  },
  {
    name: "pause_task",
    file: "pause-task.ts",
    description: "Pause a scheduled task.",
    schema: { task_id: z.string().min(1) },
    toArgs: args => ["--task-id", args.task_id],
  },
  {
    name: "resume_task",
    file: "resume-task.ts",
    description: "Resume a paused task.",
    schema: { task_id: z.string().min(1) },
    toArgs: args => ["--task-id", args.task_id],
  },
  {
    name: "cancel_task",
    file: "cancel-task.ts",
    description: "Cancel and delete a scheduled task.",
    schema: { task_id: z.string().min(1) },
    toArgs: args => ["--task-id", args.task_id],
  },
];

await main();