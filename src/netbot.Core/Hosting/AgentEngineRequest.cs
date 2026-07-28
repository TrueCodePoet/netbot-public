namespace netbot.Core.Hosting;

public sealed record AgentEngineRequest(
    string GroupFolder,
    string ChatJid,
    string Prompt,
    string? SessionId,
    bool IsScheduledTask = false,
    string? CorrelationId = null
);
