namespace netbot.Core.Runtime;

public sealed record RuntimeSelectionContext(
    string? BotRuntimeImage,
    string? ExplicitEngine
);