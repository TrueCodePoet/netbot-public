namespace netbot.Core.Runtime;

public sealed record AgentRunRequest(
    string GroupFolder,
    string ChatJid,
    string Prompt,
    string? SessionId,
    bool IsScheduledTask = false,
    string? CorrelationId = null,
    string? SystemPrompt = null
);