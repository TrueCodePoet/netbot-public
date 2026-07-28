using System.Text.Json;
using netbot.Core.Runtime;
using netbot.Core.Skills;

namespace netbot.App;

public enum ContainerGuardMode
{
    On,
    Off
}

public enum SkillExecutionMode
{
    Host,
    Container
}

public sealed record SkillContainerImages(
    string? DefaultImage,
    string? DotNetImage,
    string? PythonImage,
    string? TypeScriptImage,
    string? DockerfilePath,
    string? ContextPath
);

public sealed record RuntimeExecutionConfig(
    string? Engine,
    string? Model,
    string? BotRuntimeImage,
    string? ReasoningEffort,
    RuntimePermissionPolicy PermissionPolicy,
    AgentToolPolicy ToolPolicy,
    AgentChannelPolicy ChannelPolicy
);

public sealed record ContainerExecutionConfig(
    ContainerGuardMode GuardMode,
    string? GuardImage,
    SkillExecutionMode SkillMode,
    SkillContainerImages SkillImages,
    bool AutoBuild,
    bool AutoPull,
    RuntimeExecutionConfig Runtime)
{
    public static ContainerExecutionConfig FromEnvironment(string rootPath)
    {
        var guardMode = ParseGuardMode(Environment.GetEnvironmentVariable("NETBOT_CONTAINER_GUARD_MODE")) ?? ContainerGuardMode.On;
        var guardImage = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_IMAGE");
        var skillMode = ParseSkillMode(Environment.GetEnvironmentVariable("NETBOT_SKILL_EXECUTION_MODE")) ?? SkillExecutionMode.Host;
        var defaultImage = Environment.GetEnvironmentVariable("NETBOT_SKILL_CONTAINER_IMAGE") ?? "netbot-skill-runner:local";
        var dotnetImage = Environment.GetEnvironmentVariable("NETBOT_SKILL_CONTAINER_IMAGE_DOTNET");
        var pythonImage = Environment.GetEnvironmentVariable("NETBOT_SKILL_CONTAINER_IMAGE_PYTHON");
        var typescriptImage = Environment.GetEnvironmentVariable("NETBOT_SKILL_CONTAINER_IMAGE_TYPESCRIPT");
        var dockerfile = Environment.GetEnvironmentVariable("NETBOT_SKILL_CONTAINER_DOCKERFILE")
            ?? Path.Combine(rootPath, "containers", "skills", "Dockerfile");
        var context = Environment.GetEnvironmentVariable("NETBOT_SKILL_CONTAINER_CONTEXT") ?? rootPath;

        var autoBuild = ParseBool(Environment.GetEnvironmentVariable("NETBOT_CONTAINER_AUTO_BUILD")) ?? true;
        var autoPull = ParseBool(Environment.GetEnvironmentVariable("NETBOT_CONTAINER_AUTO_PULL")) ?? true;
        var runtime = new RuntimeExecutionConfig(
            Engine: FirstNonEmpty(
                Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ENGINE"),
                Environment.GetEnvironmentVariable("NETBOT_AGENT_RUNTIME_ENGINE")),
            Model: ResolveRuntimeModelFromEnvironment(),
            BotRuntimeImage: Environment.GetEnvironmentVariable("NETBOT_BOT_CONTAINER_IMAGE"),
            ReasoningEffort: ResolveRuntimeReasoningEffortFromEnvironment(),
            PermissionPolicy: ResolveRuntimePermissionPolicyFromEnvironment(),
            ToolPolicy: AgentToolPolicy.Default,
            ChannelPolicy: AgentChannelPolicy.Default);

        return new ContainerExecutionConfig(
            guardMode,
            guardImage,
            skillMode,
            new SkillContainerImages(defaultImage, dotnetImage, pythonImage, typescriptImage, dockerfile, context),
            autoBuild,
            autoPull,
            runtime);
    }

    public ContainerExecutionConfig ApplyOverrides(ContainerExecutionOverrides? overrides)
    {
        if (overrides is null)
        {
            return this;
        }

        var guardMode = overrides.ContainerGuard?.Mode is null ? GuardMode : ParseGuardMode(overrides.ContainerGuard.Mode) ?? GuardMode;
        var guardImage = overrides.ContainerGuard?.Image ?? GuardImage;

        var skillMode = overrides.SkillExecution?.Mode is null ? SkillMode : ParseSkillMode(overrides.SkillExecution.Mode) ?? SkillMode;
        var defaultImage = overrides.SkillExecution?.Image ?? SkillImages.DefaultImage;

        var dotnetImage = GetImageOverride(overrides.SkillExecution?.ImageByRuntime, "dotnet") ?? SkillImages.DotNetImage;
        var pythonImage = GetImageOverride(overrides.SkillExecution?.ImageByRuntime, "python") ?? SkillImages.PythonImage;
        var typescriptImage = GetImageOverride(overrides.SkillExecution?.ImageByRuntime, "typescript") ?? SkillImages.TypeScriptImage;

        var dockerfile = overrides.SkillExecution?.Dockerfile ?? SkillImages.DockerfilePath;
        var context = overrides.SkillExecution?.Context ?? SkillImages.ContextPath;

        var autoBuild = overrides.Container?.AutoBuild ?? AutoBuild;
        var autoPull = overrides.Container?.AutoPull ?? AutoPull;
        var runtime = new RuntimeExecutionConfig(
            Engine: overrides.Runtime?.Engine ?? Runtime.Engine,
            Model: overrides.Runtime?.Model ?? Runtime.Model,
            BotRuntimeImage: overrides.Runtime?.BotRuntimeImage ?? Runtime.BotRuntimeImage,
            ReasoningEffort: overrides.Runtime?.ReasoningEffort is null
                ? Runtime.ReasoningEffort
                : NormalizeReasoningEffort(overrides.Runtime.ReasoningEffort),
            PermissionPolicy: ApplyPermissionOverrides(Runtime.PermissionPolicy, overrides.Runtime?.Permissions),
            ToolPolicy: ApplyToolPolicyOverrides(Runtime.ToolPolicy, overrides.Runtime?.Tools),
            ChannelPolicy: ApplyChannelPolicyOverrides(Runtime.ChannelPolicy, overrides.Runtime?.Channels));

        return new ContainerExecutionConfig(
            guardMode,
            guardImage,
            skillMode,
            new SkillContainerImages(defaultImage, dotnetImage, pythonImage, typescriptImage, dockerfile, context),
            autoBuild,
            autoPull,
            runtime);
    }

    public string ResolveSkillImage(ScriptRuntimeKind kind)
    {
        return kind switch
        {
            ScriptRuntimeKind.DotNet => SkillImages.DotNetImage ?? SkillImages.DefaultImage ?? string.Empty,
            ScriptRuntimeKind.Python => SkillImages.PythonImage ?? SkillImages.DefaultImage ?? string.Empty,
            ScriptRuntimeKind.TypeScript => SkillImages.TypeScriptImage ?? SkillImages.DefaultImage ?? string.Empty,
            _ => SkillImages.DefaultImage ?? string.Empty
        };
    }

    public static ContainerExecutionOverrides? ParseOverrides(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ContainerExecutionOverrides>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch
        {
            return null;
        }
    }

    public static string SerializeOverrides(ContainerExecutionOverrides overrides)
    {
        return JsonSerializer.Serialize(overrides, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = true,
        });
    }

    private static ContainerGuardMode? ParseGuardMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return null;
        }

        return string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase) ? ContainerGuardMode.Off : ContainerGuardMode.On;
    }

    private static SkillExecutionMode? ParseSkillMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return null;
        }

        return string.Equals(mode, "container", StringComparison.OrdinalIgnoreCase) ? SkillExecutionMode.Container : SkillExecutionMode.Host;
    }

    private static bool? ParseBool(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetImageOverride(Dictionary<string, string>? overrides, string key)
    {
        if (overrides is null || overrides.Count == 0)
        {
            return null;
        }

        if (overrides.TryGetValue(key, out var value))
        {
            return value;
        }

        var lowered = key.ToLowerInvariant();
        foreach (var pair in overrides)
        {
            if (string.Equals(pair.Key, lowered, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static string? ResolveRuntimeModelFromEnvironment()
    {
        return FirstNonEmpty(
            Environment.GetEnvironmentVariable("COPILOT_MODEL"),
            Environment.GetEnvironmentVariable("OPENAI_MODEL"),
            Environment.GetEnvironmentVariable("AZURE_OPENAI_MODEL"),
            Environment.GetEnvironmentVariable("ANTHROPIC_MODEL"));
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static RuntimePermissionPolicy ResolveRuntimePermissionPolicyFromEnvironment()
    {
        return new RuntimePermissionPolicy(
            AllowRead: ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_READ")) ?? true,
            AllowWrite: ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_WRITE")) ?? true,
            AllowShell: ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_SHELL")) ?? true,
            AllowUrl: ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_URL")) ?? true,
            AllowMcp: ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_MCP")) ?? true,
            AllowCustomTools: ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_CUSTOM_TOOLS")) ?? true);
    }

    public static string? NormalizeReasoningEffort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "low" => "low",
            "medium" => "medium",
            "high" => "high",
            _ => null
        };
    }

    private static string? ResolveRuntimeReasoningEffortFromEnvironment()
    {
        return NormalizeReasoningEffort(
            FirstNonEmpty(
                Environment.GetEnvironmentVariable("NETBOT_RUNTIME_REASONING_EFFORT"),
                Environment.GetEnvironmentVariable("OPENAI_REASONING_EFFORT"),
                Environment.GetEnvironmentVariable("COPILOT_REASONING_EFFORT")));
    }

    private static RuntimePermissionPolicy ApplyPermissionOverrides(RuntimePermissionPolicy current, RuntimePermissionOverrides? overrides)
    {
        if (overrides is null)
        {
            return current;
        }

        return current with
        {
            AllowRead = overrides.AllowRead ?? current.AllowRead,
            AllowWrite = overrides.AllowWrite ?? current.AllowWrite,
            AllowShell = overrides.AllowShell ?? current.AllowShell,
            AllowUrl = overrides.AllowUrl ?? current.AllowUrl,
            AllowMcp = overrides.AllowMcp ?? current.AllowMcp,
            AllowCustomTools = overrides.AllowCustomTools ?? current.AllowCustomTools,
        };
    }

    private static AgentToolPolicy ApplyToolPolicyOverrides(AgentToolPolicy current, AgentToolPolicyOverrides? overrides)
    {
        if (overrides is null)
        {
            return current;
        }

        var configured = overrides.ToolIds?
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new AgentToolPolicy(configured is { Length: > 0 } ? configured : current.AllowedToolIds);
    }

    private static AgentChannelPolicy ApplyChannelPolicyOverrides(AgentChannelPolicy current, AgentChannelPolicyOverrides? overrides)
    {
        if (overrides is null)
        {
            return current;
        }

        var channels = overrides.ChannelIds?
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new AgentChannelPolicy(
            AllowedChannelIds: channels is { Length: > 0 } ? channels : current.AllowedChannelIds,
            DefaultTargetJid: string.IsNullOrWhiteSpace(overrides.DefaultTargetJid)
                ? current.DefaultTargetJid
                : overrides.DefaultTargetJid.Trim(),
            AllowCrossChannelResponses: overrides.AllowCrossChannelResponses ?? current.AllowCrossChannelResponses);
    }
}

public sealed record ContainerExecutionOverrides(
    ContainerGuardOverrides? ContainerGuard,
    SkillExecutionOverrides? SkillExecution,
    ContainerBehaviorOverrides? Container,
    RuntimeExecutionOverrides? Runtime
);

public sealed record ContainerGuardOverrides(string? Mode, string? Image);

public sealed record SkillExecutionOverrides(
    string? Mode,
    string? Image,
    Dictionary<string, string>? ImageByRuntime,
    string? Dockerfile,
    string? Context
);

public sealed record ContainerBehaviorOverrides(bool? AutoBuild, bool? AutoPull);

public sealed record RuntimeExecutionOverrides(
    string? Engine,
    string? Model,
    string? BotRuntimeImage,
    string? ReasoningEffort,
    RuntimePermissionOverrides? Permissions,
    AgentToolPolicyOverrides? Tools,
    AgentChannelPolicyOverrides? Channels
);

public sealed record RuntimePermissionOverrides(
    bool? AllowRead,
    bool? AllowWrite,
    bool? AllowShell,
    bool? AllowUrl,
    bool? AllowMcp,
    bool? AllowCustomTools
);

public sealed record AgentToolPolicyOverrides(string? Mode, string[]? ToolIds);

public sealed record AgentChannelPolicyOverrides(
    string[]? ChannelIds,
    string? DefaultTargetJid,
    bool? AllowCrossChannelResponses
);