using netbot.App;
using netbot.Core.Runtime;

namespace netbot.Integration.Tests;

public sealed class DeterministicRuntimeSelectionPolicyTests
{
    private readonly DeterministicRuntimeSelectionPolicy policy = new();

    [Fact]
    public void Select_WithoutBotImage_UsesHostFallback()
    {
        var decision = policy.Select(
            new AgentRunRequest("main", "main@g.us", "hello", null),
            new RuntimeSelectionContext(BotRuntimeImage: null, ExplicitEngine: null));

        Assert.Equal(RuntimeEngineKind.HostFallback, decision.Engine);
        Assert.False(decision.RunInBotContainer);
        Assert.Equal("host", decision.BridgeMode);
    }

    [Fact]
    public void Select_WithBotImage_UsesCopilotSdk()
    {
        var decision = policy.Select(
            new AgentRunRequest("main", "main@g.us", "hello", null),
            new RuntimeSelectionContext(BotRuntimeImage: "netbot-bot:local", ExplicitEngine: null));

        Assert.Equal(RuntimeEngineKind.CopilotSdk, decision.Engine);
        Assert.True(decision.RunInBotContainer);
        Assert.Equal("copilot-sdk", decision.BridgeMode);
        Assert.Equal("copilot-sdk", decision.CapabilityModeLabel);
    }

    [Fact]
    public void Select_WithBotImage_StillUsesCopilotSdkWhenCredentialsChange()
    {
        var decision = policy.Select(
            new AgentRunRequest("main", "main@g.us", "hello", null),
            new RuntimeSelectionContext(BotRuntimeImage: "netbot-bot:local", ExplicitEngine: null));

        Assert.Equal(RuntimeEngineKind.CopilotSdk, decision.Engine);
        Assert.True(decision.RunInBotContainer);
        Assert.Equal("copilot-sdk", decision.BridgeMode);
        Assert.Equal("copilot-sdk", decision.CapabilityModeLabel);
    }

    [Fact]
    public void Select_WithExplicitCopilotSdk_UsesCopilotSdkDecision()
    {
        var decision = policy.Select(
            new AgentRunRequest("main", "main@g.us", "hello", null),
            new RuntimeSelectionContext(BotRuntimeImage: "netbot-bot:local", ExplicitEngine: "copilot-sdk"));

        Assert.Equal(RuntimeEngineKind.CopilotSdk, decision.Engine);
        Assert.True(decision.RunInBotContainer);
        Assert.Equal("copilot-sdk", decision.BridgeMode);
        Assert.Equal("copilot-sdk", decision.CapabilityModeLabel);
    }

    [Fact]
    public void Select_WithExplicitOpenAiCompat_UsesOpenAiCompatDecision()
    {
        var decision = policy.Select(
            new AgentRunRequest("main", "main@g.us", "hello", null),
            new RuntimeSelectionContext(BotRuntimeImage: "netbot-bot:local", ExplicitEngine: "openai-compat"));

        Assert.Equal(RuntimeEngineKind.OpenAiCompat, decision.Engine);
        Assert.True(decision.RunInBotContainer);
        Assert.Equal("openai-compat", decision.BridgeMode);
        Assert.Equal("openai-compat", decision.CapabilityModeLabel);
    }
}