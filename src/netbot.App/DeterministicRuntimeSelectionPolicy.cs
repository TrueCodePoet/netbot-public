using netbot.Core.Runtime;

namespace netbot.App;

public sealed class DeterministicRuntimeSelectionPolicy : IRuntimeSelectionPolicy
{
    public RuntimeSelectionDecision Select(AgentRunRequest request, RuntimeSelectionContext context)
    {
        var explicitEngine = ParseExplicitEngine(context.ExplicitEngine);
        if (explicitEngine is not null)
        {
            return BuildDecision(explicitEngine.Value, context.BotRuntimeImage);
        }

        if (string.IsNullOrWhiteSpace(context.BotRuntimeImage))
        {
            return BuildDecision(RuntimeEngineKind.HostFallback, context.BotRuntimeImage);
        }

        return BuildDecision(RuntimeEngineKind.CopilotSdk, context.BotRuntimeImage);
    }

    private static RuntimeSelectionDecision BuildDecision(RuntimeEngineKind engine, string? botRuntimeImage)
    {
        return engine switch
        {
            RuntimeEngineKind.HostFallback => new RuntimeSelectionDecision(
                Engine: engine,
                RunInBotContainer: false,
                BotRuntimeImage: null,
                BridgeMode: "host",
                CapabilityModeLabel: "none"),

            RuntimeEngineKind.OpenAiCompat => new RuntimeSelectionDecision(
                Engine: engine,
                RunInBotContainer: true,
                BotRuntimeImage: botRuntimeImage,
                BridgeMode: "openai-compat",
                CapabilityModeLabel: "openai-compat"),

            RuntimeEngineKind.CopilotSdk => new RuntimeSelectionDecision(
                Engine: engine,
                RunInBotContainer: true,
                BotRuntimeImage: botRuntimeImage,
                BridgeMode: "copilot-sdk",
                CapabilityModeLabel: "copilot-sdk"),

            RuntimeEngineKind.ClaudeCli => new RuntimeSelectionDecision(
                Engine: engine,
                RunInBotContainer: true,
                BotRuntimeImage: botRuntimeImage,
                BridgeMode: "claude-cli",
                CapabilityModeLabel: "claude-cli"),

            _ => new RuntimeSelectionDecision(
                Engine: RuntimeEngineKind.HostFallback,
                RunInBotContainer: false,
                BotRuntimeImage: null,
                BridgeMode: "host",
                CapabilityModeLabel: "none")
        };
    }

    private static RuntimeEngineKind? ParseExplicitEngine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "host" => RuntimeEngineKind.HostFallback,
            "openai-compat" => RuntimeEngineKind.OpenAiCompat,
            "copilot-sdk" => RuntimeEngineKind.CopilotSdk,
            "claude-cli" => RuntimeEngineKind.ClaudeCli,
            _ => null
        };
    }
}