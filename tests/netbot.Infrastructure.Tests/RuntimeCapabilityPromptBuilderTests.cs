using System.Text;
using netbot.Core.Runtime;
using netbot.Core.Skills;
using netbot.Infrastructure.Prompts;

namespace netbot.Infrastructure.Tests;

public sealed class RuntimeCapabilityPromptBuilderTests
{
    [Fact]
    public void AppendPlatformCapabilitiesAndSkills_NoDirectPermissions_DisablesDirectToolClaims()
    {
        var profile = RuntimeCapabilityProfileFactory.Build("copilot-sdk", new RuntimePermissionPolicy(
            AllowRead: false,
            AllowWrite: false,
            AllowShell: false,
            AllowUrl: false,
            AllowMcp: false,
            AllowCustomTools: false));

        var sb = new StringBuilder();
        RuntimeCapabilityPromptBuilder.AppendPlatformCapabilitiesAndSkills(sb, profile,
            [
                new SkillManifestEntry("research", "Research helper", "typescript", "main.ts")
            ]);

        var prompt = sb.ToString();
        Assert.Contains("no direct agent-invoked tools", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("do **not** claim to run commands", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Sub-agent delegation is currently unavailable", prompt, StringComparison.Ordinal);
        Assert.Contains("cannot directly invoke skill scripts", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TOOLS.md is workspace guidance only", prompt, StringComparison.Ordinal);
        Assert.False(RuntimeCapabilityPromptBuilder.HasDirectRuntimeToolSupport(profile));
        Assert.Equal("none", RuntimeCapabilityPromptBuilder.CurrentToolModeLabel(profile));
    }

    [Fact]
    public void AppendPlatformCapabilitiesAndSkills_ShellAndReadPermissions_ListsOnlyAllowedTools()
    {
        var profile = RuntimeCapabilityProfileFactory.Build("copilot-sdk", new RuntimePermissionPolicy(
            AllowRead: true,
            AllowWrite: false,
            AllowShell: true,
            AllowUrl: false,
            AllowMcp: false,
            AllowCustomTools: false));

        var sb = new StringBuilder();
        RuntimeCapabilityPromptBuilder.AppendPlatformCapabilitiesAndSkills(sb, profile, []);

        var prompt = sb.ToString();
        Assert.Contains("currently exposes direct agent-invoked tools", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("**exec**", prompt, StringComparison.Ordinal);
        Assert.Contains("**read_file**", prompt, StringComparison.Ordinal);
        Assert.Contains("Sub-agent delegation is currently unavailable", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("**write_file**", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("**web_fetch**", prompt, StringComparison.Ordinal);
        Assert.True(RuntimeCapabilityPromptBuilder.HasDirectRuntimeToolSupport(profile));
        Assert.Equal("direct", RuntimeCapabilityPromptBuilder.CurrentToolModeLabel(profile));
    }

    [Fact]
    public void AppendPlatformCapabilitiesAndSkills_CustomToolPermission_AdvertisesCustomToolsAndSubAgents()
    {
        var profile = RuntimeCapabilityProfileFactory.Build("copilot-sdk", new RuntimePermissionPolicy(
            AllowRead: false,
            AllowWrite: false,
            AllowShell: false,
            AllowUrl: false,
            AllowMcp: false,
            AllowCustomTools: true));

        var sb = new StringBuilder();
        RuntimeCapabilityPromptBuilder.AppendPlatformCapabilitiesAndSkills(sb, profile, []);

        var prompt = sb.ToString();
        Assert.Contains("**custom-tool**", prompt, StringComparison.Ordinal);
        Assert.Contains("For complex or long-running tasks, delegate work to a sub-agent:", prompt, StringComparison.Ordinal);
        Assert.True(RuntimeCapabilityPromptBuilder.HasDirectRuntimeToolSupport(profile));
        Assert.Equal("direct", RuntimeCapabilityPromptBuilder.CurrentToolModeLabel(profile));
    }

    [Fact]
    public void AppendPlatformCapabilitiesAndSkills_UnsupportedEngine_DoesNotAdvertiseDirectTools()
    {
        var profile = RuntimeCapabilityProfileFactory.Build("unsupported-engine", new RuntimePermissionPolicy(
            AllowRead: true,
            AllowWrite: true,
            AllowShell: true,
            AllowUrl: true,
            AllowMcp: true,
            AllowCustomTools: true));

        var sb = new StringBuilder();
        RuntimeCapabilityPromptBuilder.AppendPlatformCapabilitiesAndSkills(sb, profile, []);

        var prompt = sb.ToString();
        Assert.Contains("no direct agent-invoked tools", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("**exec**", prompt, StringComparison.Ordinal);
        Assert.False(RuntimeCapabilityPromptBuilder.HasDirectRuntimeToolSupport(profile));
        Assert.Equal("none", RuntimeCapabilityPromptBuilder.CurrentToolModeLabel(profile));
    }
}