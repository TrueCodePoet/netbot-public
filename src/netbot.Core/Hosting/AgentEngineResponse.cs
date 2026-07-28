namespace netbot.Core.Hosting;

public sealed record AgentEngineResponse(
    bool Succeeded,
    string? Result,
    string? NewSessionId,
    string? Error
);
