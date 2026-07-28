namespace netbot.Core.Runtime;

public sealed record RuntimeCapabilityProfile(
    string Engine,
    bool Streaming,
    bool SessionResume,
    bool ReasoningDeltas,
    bool ToolStartEvents,
    bool SupportsSkills,
    bool SupportsSubAgents,
    IReadOnlyList<string> DirectTools,
    IReadOnlyList<string> AllowedAgentTools,
    IReadOnlyList<string> AllowedChannels,
    bool AllowCrossChannelResponses,
    IReadOnlyDictionary<string, bool> Permissions)
{
    public bool HasDirectToolSupport => DirectTools.Count > 0;

    public string ToolModeLabel => HasDirectToolSupport ? "direct" : "none";

    public IReadOnlyList<string> CapabilityFlags()
    {
        var flags = new List<string>(16);
        if (Streaming)
        {
            flags.Add("streaming");
        }

        if (SessionResume)
        {
            flags.Add("session-resume");
        }

        if (ReasoningDeltas)
        {
            flags.Add("reasoning-deltas");
        }

        if (ToolStartEvents)
        {
            flags.Add("tool-start-events");
        }

        if (SupportsSkills)
        {
            flags.Add("skill-directories");
        }

        if (SupportsSubAgents)
        {
            flags.Add("sub-agents");
        }

        foreach (var tool in DirectTools)
        {
            flags.Add($"tool:{tool}");
        }

        foreach (var tool in AllowedAgentTools)
        {
            flags.Add($"agent-tool:{tool}");
        }

        foreach (var channel in AllowedChannels)
        {
            flags.Add($"channel:{channel}");
        }

        if (AllowCrossChannelResponses)
        {
            flags.Add("cross-channel:allow");
        }

        foreach (var (permission, allowed) in Permissions.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            flags.Add($"permission:{permission}={(allowed ? "allow" : "deny")}");
        }

        return flags;
    }
}

public static class RuntimeCapabilityProfileFactory
{
    public static RuntimeCapabilityProfile Build(
        string? engine,
        RuntimePermissionPolicy permissionPolicy,
        AgentToolPolicy? toolPolicy = null,
        AgentChannelPolicy? channelPolicy = null)
    {
        var normalizedEngine = NormalizeEngine(engine);
        return normalizedEngine switch
        {
            "openai-compat" => BuildOpenAiCompatProfile(),
            "copilot-sdk" => BuildCopilotSdkProfile(permissionPolicy, toolPolicy ?? AgentToolPolicy.Default, channelPolicy ?? AgentChannelPolicy.Default),
            "claude-cli" => BuildClaudeSdkProfile(permissionPolicy, toolPolicy ?? AgentToolPolicy.Default, channelPolicy ?? AgentChannelPolicy.Default),
            _ => BuildUnsupportedProfile(normalizedEngine),
        };
    }

    private static RuntimeCapabilityProfile BuildOpenAiCompatProfile()
    {
        return new RuntimeCapabilityProfile(
            Engine: "openai-compat",
            Streaming: false,
            SessionResume: true,
            ReasoningDeltas: false,
            ToolStartEvents: false,
            SupportsSkills: false,
            SupportsSubAgents: false,
            DirectTools: Array.Empty<string>(),
            AllowedAgentTools: Array.Empty<string>(),
            AllowedChannels: Array.Empty<string>(),
            AllowCrossChannelResponses: false,
            Permissions: BuildPermissionMap(new RuntimePermissionPolicy(
                AllowRead: false,
                AllowWrite: false,
                AllowShell: false,
                AllowUrl: false,
                AllowMcp: false,
                AllowCustomTools: false), supportsDirectTools: false));
    }

    private static RuntimeCapabilityProfile BuildCopilotSdkProfile(
        RuntimePermissionPolicy permissionPolicy,
        AgentToolPolicy toolPolicy,
        AgentChannelPolicy channelPolicy)
    {
        var permissions = BuildPermissionMap(permissionPolicy, supportsDirectTools: true);
        var directTools = BuildDirectTools(permissions);
        var allowedAgentTools = permissionPolicy.AllowCustomTools
            ? toolPolicy.NormalizedAllowedToolIds
            : [];
        var supportsSkills = directTools.Contains("exec", StringComparer.Ordinal) || directTools.Contains("custom-tool", StringComparer.Ordinal);
        var supportsSubAgents = supportsSkills && allowedAgentTools.Any(toolId => AgentToolCatalog.Find(toolId)?.SupportsSubAgents == true);

        return new RuntimeCapabilityProfile(
            Engine: "copilot-sdk",
            Streaming: true,
            SessionResume: true,
            ReasoningDeltas: true,
            ToolStartEvents: true,
            SupportsSkills: supportsSkills,
            SupportsSubAgents: supportsSubAgents,
            DirectTools: directTools,
            AllowedAgentTools: allowedAgentTools,
            AllowedChannels: channelPolicy.NormalizedAllowedChannelIds,
            AllowCrossChannelResponses: channelPolicy.AllowCrossChannelResponses,
            Permissions: permissions);
    }

    private static RuntimeCapabilityProfile BuildUnsupportedProfile(string engine)
    {
        return new RuntimeCapabilityProfile(
            Engine: engine,
            Streaming: false,
            SessionResume: false,
            ReasoningDeltas: false,
            ToolStartEvents: false,
            SupportsSkills: false,
            SupportsSubAgents: false,
            DirectTools: Array.Empty<string>(),
            AllowedAgentTools: Array.Empty<string>(),
            AllowedChannels: Array.Empty<string>(),
            AllowCrossChannelResponses: false,
            Permissions: BuildPermissionMap(new RuntimePermissionPolicy(
                AllowRead: false,
                AllowWrite: false,
                AllowShell: false,
                AllowUrl: false,
                AllowMcp: false,
                AllowCustomTools: false), supportsDirectTools: false));
    }

    private static RuntimeCapabilityProfile BuildClaudeSdkProfile(
        RuntimePermissionPolicy permissionPolicy,
        AgentToolPolicy toolPolicy,
        AgentChannelPolicy channelPolicy)
    {
        var permissions = BuildPermissionMap(permissionPolicy, supportsDirectTools: true);
        var directTools = BuildDirectTools(permissions);
        var allowedAgentTools = permissionPolicy.AllowCustomTools
            ? toolPolicy.NormalizedAllowedToolIds
            : [];
        var supportsSkills = directTools.Contains("exec", StringComparer.Ordinal) || directTools.Contains("custom-tool", StringComparer.Ordinal);
        var supportsSubAgents = supportsSkills && allowedAgentTools.Any(toolId => AgentToolCatalog.Find(toolId)?.SupportsSubAgents == true);

        return new RuntimeCapabilityProfile(
            Engine: "claude-cli",
            Streaming: true,
            SessionResume: true,
            ReasoningDeltas: false,
            ToolStartEvents: true,
            SupportsSkills: supportsSkills,
            SupportsSubAgents: supportsSubAgents,
            DirectTools: directTools,
            AllowedAgentTools: allowedAgentTools,
            AllowedChannels: channelPolicy.NormalizedAllowedChannelIds,
            AllowCrossChannelResponses: channelPolicy.AllowCrossChannelResponses,
            Permissions: permissions);
    }

    private static IReadOnlyDictionary<string, bool> BuildPermissionMap(RuntimePermissionPolicy permissionPolicy, bool supportsDirectTools)
    {
        return new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            [RuntimePermissionKinds.Read] = supportsDirectTools && permissionPolicy.AllowRead,
            [RuntimePermissionKinds.Write] = supportsDirectTools && permissionPolicy.AllowWrite,
            [RuntimePermissionKinds.Shell] = supportsDirectTools && permissionPolicy.AllowShell,
            [RuntimePermissionKinds.Url] = supportsDirectTools && permissionPolicy.AllowUrl,
            [RuntimePermissionKinds.Mcp] = supportsDirectTools && permissionPolicy.AllowMcp,
            [RuntimePermissionKinds.CustomTool] = supportsDirectTools && permissionPolicy.AllowCustomTools,
        };
    }

    private static IReadOnlyList<string> BuildDirectTools(IReadOnlyDictionary<string, bool> permissions)
    {
        var tools = new List<string>(6);
        if (permissions.TryGetValue(RuntimePermissionKinds.Shell, out var allowShell) && allowShell)
        {
            tools.Add("exec");
        }

        if (permissions.TryGetValue(RuntimePermissionKinds.Read, out var allowRead) && allowRead)
        {
            tools.Add("read_file");
            tools.Add("list_dir");
        }

        if (permissions.TryGetValue(RuntimePermissionKinds.Write, out var allowWrite) && allowWrite)
        {
            tools.Add("write_file");
        }

        if (permissions.TryGetValue(RuntimePermissionKinds.Url, out var allowUrl) && allowUrl)
        {
            tools.Add("web_fetch");
        }

        if (permissions.TryGetValue(RuntimePermissionKinds.Mcp, out var allowMcp) && allowMcp)
        {
            tools.Add("mcp");
        }

        if (permissions.TryGetValue(RuntimePermissionKinds.CustomTool, out var allowCustomTools) && allowCustomTools)
        {
            tools.Add("custom-tool");
        }

        return tools;
    }

    private static string NormalizeEngine(string? engine)
    {
        var normalized = engine?.Trim().ToLowerInvariant();
        return string.IsNullOrWhiteSpace(normalized) ? "copilot-sdk" : normalized;
    }
}