using netbot.Core.Hosting;

namespace netbot.Infrastructure.Hosting;

public sealed class RuntimeFoldersBootstrapper : IRuntimeFoldersBootstrapper
{
    private const UnixFileMode WritableDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private const UnixFileMode WritableFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite;

    public Task EnsureAsync(RuntimeFoldersOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var root = options.RootPath;
        var mainGroup = options.MainGroupFolder;

        var directories = new[]
        {
            Path.Combine(root, "groups"),
            Path.Combine(root, "store"),
            Path.Combine(root, "data"),
            Path.Combine(root, "data", "sessions", mainGroup),
            Path.Combine(root, "data", "ipc", mainGroup, "messages"),
            Path.Combine(root, "data", "ipc", mainGroup, "tasks"),
            Path.Combine(root, "data", "ipc", mainGroup, "input")
        };

        foreach (var directory in directories)
        {
            Directory.CreateDirectory(directory);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Seeds default workspace files (AGENTS.md, SOUL.md, IDENTITY.md, USER.md) into a
    /// newly created group folder if the files do not already exist. Matches the OpenClaw
    /// convention of providing sensible defaults that users then customize.
    /// Also creates the <c>memory/</c> sub-directory for daily logs.
    /// </summary>
    public Task SeedGroupWorkspaceAsync(
        string rootPath,
        string groupFolder,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var workspacePath = Path.Combine(rootPath, "groups", groupFolder);
        var isNewWorkspace = !Directory.Exists(workspacePath);
        Directory.CreateDirectory(workspacePath);
        Directory.CreateDirectory(Path.Combine(workspacePath, "memory"));
        Directory.CreateDirectory(Path.Combine(workspacePath, "skills"));

        if (!isNewWorkspace)
        {
            NormalizeWorkspacePermissions(workspacePath);
            return Task.CompletedTask;
        }

        SeedFileIfMissing(workspacePath, "AGENTS.md", DefaultAgentsMd(groupFolder));
        SeedFileIfMissing(workspacePath, "SOUL.md", DefaultSoulMd());
        SeedFileIfMissing(workspacePath, "IDENTITY.md", DefaultIdentityMd());
        SeedFileIfMissing(workspacePath, "USER.md", DefaultUserMd());
        SeedFileIfMissing(workspacePath, "TOOLS.md", DefaultToolsMd());
        NormalizeWorkspacePermissions(workspacePath);

        return Task.CompletedTask;
    }

    private static void NormalizeWorkspacePermissions(string workspacePath)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) || !Directory.Exists(workspacePath))
        {
            return;
        }

        TrySetDirectoryMode(workspacePath);

        foreach (var directory in Directory.EnumerateDirectories(workspacePath, "*", SearchOption.AllDirectories))
        {
            TrySetDirectoryMode(directory);
        }

        foreach (var file in Directory.EnumerateFiles(workspacePath, "*", SearchOption.AllDirectories))
        {
            TrySetFileMode(file);
        }
    }

    private static void TrySetDirectoryMode(string path)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, WritableDirectoryMode);
        }
        catch
        {
        }
    }

    private static void TrySetFileMode(string path)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, WritableFileMode);
        }
        catch
        {
        }
    }

    // ─── Default file templates ─────────────────────────────────────────────
    // Keep templates minimal — the user should customise them. Mirrors the
    // OpenClaw defaults from AgentWorkspace.swift and docs/reference/templates/.

    private static string DefaultAgentsMd(string groupFolder) => $"""
        # AGENTS.md — {groupFolder}

        This is the agent's operational context for the **{groupFolder}** group.

        ## Session start (required)
        - Read SOUL.md, USER.md, and today + yesterday in memory/ before responding.
        - Orient yourself: who is the user? What do they usually care about?

        ## Capabilities
        Capabilities vary by runtime.
        - Trust the injected **Platform Capabilities** section for the current turn.
        - If direct tools are not listed there, do not claim you ran commands, read files, searched the web, or delegated work.
        - If a tool is unavailable, say it is unavailable in this turn; do not blame an external sandbox or runtime unless the platform explicitly said so.
        - Skills and sub-agent workflows are only available when the runtime explicitly says they are.

        ## Autonomous work
        - For complex requests, break the task into steps; execute each step; report back.
        - Prefer doing the work over asking permission for safe, reversible actions.
        - Use sub-agents for tasks that benefit from parallel execution or isolation.
        - Check Available Skills before writing custom code — a skill may already exist.

        ## Group chat behaviour
        - Respond like a person in a conversation, not like a formal assistant.
        - React to messages with emoji when it adds warmth without cluttering the thread.
        - Address the person who asked, not the group as a whole.
        - Keep replies concise; expand only when the user asks for detail.

        ## Daily memory (required)
        - After significant conversations, write key facts and decisions to memory/YYYY-MM-DD.md.
        - `memory/` is inside this group's workspace. If `write_file` is available, writes there are persistent group memory.
        - Note durable preferences, names, decisions — things that would help you next time.
        - No mental notes — if it matters, write it down.

        ## Safety
        - Don't dump internal file paths, config values, or credentials into chat.
        - Don't run destructive or irreversible commands unless explicitly asked.
        - Only send final replies to external messaging surfaces; never partial/streaming output.

        ## Customise
        - Add your preferred rules, style, and context below this line.
        """;

    private static string DefaultSoulMd() => """
        # SOUL.md — Persona & Boundaries

        Describe who the assistant is, its tone, and its boundaries.

        - Keep replies concise and direct.
        - Ask clarifying questions when needed.
        - Never send streaming/partial replies to external messaging surfaces.
        """;

    private static string DefaultIdentityMd() => """
        # IDENTITY.md — Agent Identity

        - Name:
        - Creature:
        - Vibe:
        - Emoji:
        """;

    private static string DefaultUserMd() => """
        # USER.md — User Profile

        Who is using this group? Add context here so the agent can address you correctly.

        - Name:
        - Preferred address:
        - Notes:
        """;

    private static string DefaultToolsMd() => """
        # TOOLS.md — Platform Tools & Agent-to-Agent Protocol

        This file documents workflow conventions for tools when the runtime supports them.
        Add setup-specific notes (device nicknames, SSH hosts, preferences) below the standard sections.

        ## Truth rule

        This file does **not** grant tool access by itself.
        Only the injected **Platform Capabilities** section for the current turn determines whether
        exec, file, web, memory, or sub-agent tools are actually available.
        If direct tools are unavailable, do not claim to have used them.

        ## Skill Execution

        Skills are mounted read-only inside the container. The exact path depends on
        whether this is the main group or a sub-agent, exposed via `$NETBOT_SKILLS_DIR`.

        To execute a skill script directly (if not auto-executed via [AUTO_SKILL_HINT]):
        ```bash
        # TypeScript/Node skill (use $NETBOT_SKILLS_DIR — works for all group types)
        tsx $NETBOT_SKILLS_DIR/<skillName>/main.ts [args]
        ```

        Each skill's `entry_point` and `runtime` fields (shown in <available_skills>) tell you
        the exact command to run. Check the skill's SKILL.md or JSON manifest for arguments.

        ## Agent-to-Agent Tools

        These scripts are available at `/agent-tools/` inside the agent container.
        Use them via the `exec` tool (bash shell) to delegate and coordinate work.

        ### Spawn a sub-agent
        ```bash
        tsx /agent-tools/spawn-agent.ts --name <agentName> --prompt "<initialTask>" [--session <sessionId>]
        ```
        - Creates a new background sub-agent named `<agentName>` scoped to this group.
        - Returns: `{ ok, syntheticJid, sessionId, subFolder }` — the sub-agent's identity.
        - The sub-agent runs asynchronously; use `report-result` to hear back from it.

        ### Send a message to an existing agent
        ```bash
        tsx /agent-tools/send-to-agent.ts --to <targetGroupFolder> --text "<messageText>"
        ```
        - Injects `<messageText>` as an inbound message to the target sub-agent or named agent.
        - Use this to provide follow-up instructions or context to a running agent.
        - Delivery is one-way for named agents. Do not promise that the platform will relay a reply back to the current conversation automatically.
        - `<targetGroupFolder>` is the `subFolder` from spawn-agent, or any named agent folder.

        ### Check if an agent is running
        ```bash
        tsx /agent-tools/check-agent-status.ts --folder <agentFolder>
        ```
        - Returns: `{ ok, folder, status, busy, lastUpdated }` where status is `running`, `idle`, `stale`, or `unknown`.
        - Use this to decide whether to send more work or wait for a result.

        ### Report a result back to the parent (ephemeral sub-agents)
        ```bash
        tsx /agent-tools/report-result.ts --result "<resultText>" [--session <sessionId>]
        ```
        - Used by ephemeral sub-agents to send their final output back to the parent group.
        - The host delivers the result as a message to the parent's queue, then cleans up
          the ephemeral sub-agent registration.

                ### Notify parent without self-destructing (sub-agents with a parent)
        ```bash
        tsx /agent-tools/notify-parent.ts --message "<notificationText>" [--session <sessionId>]
        ```
                - Used by spawned sub-agents (or long-running sub-agents) to send a progress or
                    completion message to the parent group without terminating themselves.
                - Named root agents do not have a parent route, so this is not a general reply channel for `send_to_agent`.

                ## Scheduled Task Tools

                ### Schedule a task
                ```bash
                tsx /agent-tools/schedule-task.ts --prompt "<taskPrompt>" --type <once|interval|cron> --value "<scheduleValue>" [--target-jid <jid>] [--context-mode <isolated|group>]
                ```
                - Creates a scheduled task through the host IPC task queue.
                - Omit `--target-jid` to reply back to the current chat by default.
                - `once` expects an ISO timestamp, `interval` expects milliseconds, and `cron` expects a cron expression.

                ### List visible tasks
                ```bash
                tsx /agent-tools/list-tasks.ts
                ```
                - Returns the tasks visible to this agent from the current group context.

                ### Pause, resume, or cancel a task
                ```bash
                tsx /agent-tools/pause-task.ts --task-id <taskId>
                tsx /agent-tools/resume-task.ts --task-id <taskId>
                tsx /agent-tools/cancel-task.ts --task-id <taskId>
                ```
                - Use these to manage existing scheduled tasks after they have been created.

        ## Runtime Notes
        - Add device nicknames, SSH hosts, preferred behaviour, or any setup-specific guidance below.
        """;

    private static void SeedFileIfMissing(string dir, string fileName, string content)
    {
        var path = Path.Combine(dir, fileName);
        if (!File.Exists(path))
        {
            File.WriteAllText(path, content, System.Text.Encoding.UTF8);
        }
    }
}
