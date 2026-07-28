namespace netbot.Core.Runtime;

public sealed record AgentToolDefinition(
    string Id,
    string ScriptFileName,
    string DisplayName,
    string Description,
    bool SupportsSubAgents = false,
    bool SupportsTaskScheduling = false);

public static class AgentToolCatalog
{
    private static readonly IReadOnlyList<AgentToolDefinition> Definitions =
    [
        new("spawn_agent", "spawn-agent.ts", "Spawn Agent", "Create a background sub-agent for parallel work.", SupportsSubAgents: true),
        new("send_to_agent", "send-to-agent.ts", "Send To Agent", "Send one-way follow-up work to an existing agent. Named agents do not auto-reply to the caller.", SupportsSubAgents: true),
        new("check_agent_status", "check-agent-status.ts", "Check Agent Status", "Inspect whether another agent is running, idle, stale, or unknown.", SupportsSubAgents: true),
        new("report_result", "report-result.ts", "Report Result", "Return a final result from an ephemeral sub-agent to its parent.", SupportsSubAgents: true),
        new("notify_parent", "notify-parent.ts", "Notify Parent", "Send a non-terminal progress update to the parent agent.", SupportsSubAgents: true),
        new("schedule_task", "schedule-task.ts", "Schedule Task", "Create a one-time, interval, or cron task for later execution.", SupportsTaskScheduling: true),
        new("list_tasks", "list-tasks.ts", "List Tasks", "List scheduled tasks visible to this agent.", SupportsTaskScheduling: true),
        new("pause_task", "pause-task.ts", "Pause Task", "Pause a scheduled task.", SupportsTaskScheduling: true),
        new("resume_task", "resume-task.ts", "Resume Task", "Resume a paused task.", SupportsTaskScheduling: true),
        new("cancel_task", "cancel-task.ts", "Cancel Task", "Cancel and delete a scheduled task.", SupportsTaskScheduling: true),
    ];

    public static IReadOnlyList<AgentToolDefinition> All => Definitions;

    public static IReadOnlyList<string> DefaultToolIds => Definitions.Select(static definition => definition.Id).ToArray();

    public static AgentToolDefinition? Find(string? toolId)
        => Definitions.FirstOrDefault(definition => string.Equals(definition.Id, NormalizeToolId(toolId), StringComparison.Ordinal));

    public static IReadOnlyList<string> NormalizeToolIds(IEnumerable<string>? toolIds)
    {
        if (toolIds is null)
        {
            return [];
        }

        var normalized = new HashSet<string>(StringComparer.Ordinal);
        foreach (var toolId in toolIds)
        {
            var candidate = NormalizeToolId(toolId);
            if (string.IsNullOrWhiteSpace(candidate) || Find(candidate) is null)
            {
                continue;
            }

            normalized.Add(candidate);
        }

        return normalized.OrderBy(static value => value, StringComparer.Ordinal).ToArray();
    }

    public static string NormalizeToolId(string? toolId)
        => (toolId ?? string.Empty).Trim().ToLowerInvariant();
}

public sealed record AgentToolPolicy(IReadOnlyList<string> AllowedToolIds)
{
    public static AgentToolPolicy Default { get; } = new(AgentToolCatalog.DefaultToolIds);

    public IReadOnlyList<string> NormalizedAllowedToolIds
        => AgentToolCatalog.NormalizeToolIds(AllowedToolIds);

    public bool Allows(string? toolId)
        => NormalizedAllowedToolIds.Contains(AgentToolCatalog.NormalizeToolId(toolId), StringComparer.Ordinal);
}

public sealed record AgentChannelPolicy(
    IReadOnlyList<string> AllowedChannelIds,
    string? DefaultTargetJid,
    bool AllowCrossChannelResponses)
{
    public static AgentChannelPolicy Default { get; } = new([], null, false);

    public IReadOnlyList<string> NormalizedAllowedChannelIds
        => AllowedChannelIds
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public bool AllowsChannel(string? channelId)
    {
        if (NormalizedAllowedChannelIds.Count == 0)
        {
            return true;
        }

        return NormalizedAllowedChannelIds.Contains(channelId ?? string.Empty, StringComparer.OrdinalIgnoreCase);
    }
}