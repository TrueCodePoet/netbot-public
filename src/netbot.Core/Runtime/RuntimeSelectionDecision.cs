namespace netbot.Core.Runtime;

public sealed record RuntimeSelectionDecision(
    RuntimeEngineKind Engine,
    bool RunInBotContainer,
    string? BotRuntimeImage,
    string BridgeMode,
    string CapabilityModeLabel
);