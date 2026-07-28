namespace netbot.Core.Runtime;

public sealed record AgentRunResult(
    bool Succeeded,
    string? Result,
    string? NewSessionId,
    string? Error
);