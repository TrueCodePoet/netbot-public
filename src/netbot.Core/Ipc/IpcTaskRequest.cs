namespace netbot.Core.Ipc;

public sealed record IpcTaskRequest(
    string Type,
    string? TaskId = null,
    string? Prompt = null,
    string? ScheduleType = null,
    string? ScheduleValue = null,
    string? ContextMode = null,
    string? TargetJid = null,
    string? Jid = null,
    string? Name = null,
    string? Folder = null,
    string? Trigger = null,
    bool? RequiresTrigger = null,
    string? ContainerConfigJson = null,
    // spawn_agent fields
    string? SpawnName = null,
    string? SpawnPrompt = null,
    string? SpawnSessionId = null,
    string? TargetAgentId = null,
    string? RouteBindingId = null,
    // report_result fields
    string? ResultText = null,
    string? ResultSessionId = null
);
