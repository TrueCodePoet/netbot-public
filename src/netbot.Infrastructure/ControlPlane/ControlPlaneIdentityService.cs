using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using netbot.App;
using netbot.Core.Runtime;
using netbot.Core.Storage;
using netbot.Infrastructure.Channels;
using netbot.Infrastructure.Storage;

namespace netbot.Infrastructure.ControlPlane;

public sealed class ControlPlaneIdentityService(string rootPath, string installBootstrapToken)
{
    private readonly string rootPath = string.IsNullOrWhiteSpace(rootPath)
        ? Directory.GetCurrentDirectory()
        : rootPath;

    private readonly string installBootstrapToken = installBootstrapToken.Trim();

    public async Task<ControlPlaneSetupStatus> GetSetupStatusAsync(CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var admins = await store.GetAllControlAdminsAsync(cancellationToken);
        return new ControlPlaneSetupStatus(
            NeedsBootstrap: admins.Count == 0,
            AdminCount: admins.Count,
            InstallBootstrapConfigured: !string.IsNullOrWhiteSpace(installBootstrapToken));
    }

    public async Task<ControlPlaneActionResult<ControlPlaneBootstrappedAdmin>> BootstrapAdminAsync(
        string installToken,
        string? displayName,
        string? bootstrapToken,
        CancellationToken cancellationToken)
    {
        if (!VerifySecret(installBootstrapToken, installToken))
        {
            return ControlPlaneActionResult<ControlPlaneBootstrappedAdmin>.CreateFailure("invalid install bootstrap token.");
        }

        var store = await CreateStoreAsync(cancellationToken);
        var existingAdmins = await store.GetAllControlAdminsAsync(cancellationToken);
        if (existingAdmins.Count > 0)
        {
            return ControlPlaneActionResult<ControlPlaneBootstrappedAdmin>.CreateFailure("control plane admin is already bootstrapped.");
        }

        var effectiveDisplayName = string.IsNullOrWhiteSpace(displayName) ? "Administrator" : displayName.Trim();
        var effectiveBootstrapToken = string.IsNullOrWhiteSpace(bootstrapToken) ? GenerateSecretToken() : bootstrapToken.Trim();
        var admin = new ControlAdminRecord(
            AdminId: GenerateAdminId(effectiveDisplayName),
            DisplayName: effectiveDisplayName,
            BootstrapTokenHash: HashSecret(effectiveBootstrapToken),
            CreatedAt: DateTimeOffset.UtcNow,
            LastLoginAt: null);

        await store.SetControlAdminAsync(admin, cancellationToken);

        return ControlPlaneActionResult<ControlPlaneBootstrappedAdmin>.CreateSuccess(
            new ControlPlaneBootstrappedAdmin(admin.AdminId, admin.DisplayName, effectiveBootstrapToken, admin.CreatedAt),
            "bootstrapped persisted admin.");
    }

    public async Task<ControlPlaneAuthenticatedOperator?> AuthenticateOperatorAsync(string providedToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(providedToken))
        {
            return null;
        }

        var token = providedToken.Trim();
        var store = await CreateStoreAsync(cancellationToken);
        var admins = await store.GetAllControlAdminsAsync(cancellationToken);
        var tokenHash = HashSecret(token);

        foreach (var admin in admins)
        {
            if (!VerifySecretHash(admin.BootstrapTokenHash, tokenHash))
            {
                continue;
            }

            await store.UpdateControlAdminLastLoginAsync(admin.AdminId, DateTimeOffset.UtcNow, cancellationToken);
            return new ControlPlaneAuthenticatedOperator(admin.AdminId, admin.DisplayName, true);
        }

        if (VerifySecret(installBootstrapToken, token))
        {
            return new ControlPlaneAuthenticatedOperator("install-bootstrap", "Install Bootstrap", false);
        }

        return null;
    }

    public async Task<ControlPlaneActionResult<ControlPlaneAgentAccessKey>> IssueAgentAccessKeyAsync(string agentId, CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var agent = await FindAgentByIdAsync(store, agentId, cancellationToken);
        if (agent is null)
        {
            return ControlPlaneActionResult<ControlPlaneAgentAccessKey>.CreateNotFound($"agent '{agentId}' was not found.");
        }

        var accessKey = GenerateSecretToken();
        var updated = agent.Value.Group with
        {
            AgentId = agent.Value.Group.AgentId ?? agent.Value.Group.Folder,
            AgentApiKeyHash = HashSecret(accessKey)
        };

        await store.SetRegisteredGroupAsync(agent.Value.Jid, updated, cancellationToken);

        return ControlPlaneActionResult<ControlPlaneAgentAccessKey>.CreateSuccess(
            new ControlPlaneAgentAccessKey(updated.AgentId ?? updated.Folder, updated.Name, accessKey, DateTimeOffset.UtcNow),
            $"issued agent access key for {updated.Name}");
    }

    public async Task<ControlPlaneActionResult<ControlPlaneAgentAccessKeyRevocation>> RevokeAgentAccessKeyAsync(string agentId, CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var agent = await FindAgentByIdAsync(store, agentId, cancellationToken);
        if (agent is null)
        {
            return ControlPlaneActionResult<ControlPlaneAgentAccessKeyRevocation>.CreateNotFound($"agent '{agentId}' was not found.");
        }

        var updated = agent.Value.Group with { AgentApiKeyHash = null };
        await store.SetRegisteredGroupAsync(agent.Value.Jid, updated, cancellationToken);

        return ControlPlaneActionResult<ControlPlaneAgentAccessKeyRevocation>.CreateSuccess(
            new ControlPlaneAgentAccessKeyRevocation(updated.AgentId ?? updated.Folder, updated.Name, DateTimeOffset.UtcNow),
            $"revoked agent access key for {updated.Name}");
    }

    public async Task<ControlPlaneActionResult<ControlPlaneRotatedAdminToken>> RotateAdminBootstrapTokenAsync(
        string adminId,
        string? newBootstrapToken,
        CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var admin = await store.GetControlAdminByIdAsync(adminId, cancellationToken);
        if (admin is null)
        {
            return ControlPlaneActionResult<ControlPlaneRotatedAdminToken>.CreateNotFound($"admin '{adminId}' was not found.");
        }

        var effectiveToken = string.IsNullOrWhiteSpace(newBootstrapToken) ? GenerateSecretToken() : newBootstrapToken.Trim();
        await store.SetControlAdminAsync(admin with { BootstrapTokenHash = HashSecret(effectiveToken) }, cancellationToken);

        return ControlPlaneActionResult<ControlPlaneRotatedAdminToken>.CreateSuccess(
            new ControlPlaneRotatedAdminToken(admin.AdminId, admin.DisplayName, effectiveToken, DateTimeOffset.UtcNow),
            $"rotated bootstrap token for {admin.DisplayName}");
    }

    public async Task<ControlPlaneOperatorProfile?> GetOperatorProfileAsync(string adminId, CancellationToken cancellationToken)
    {
        if (string.Equals(adminId, "install-bootstrap", StringComparison.Ordinal))
        {
            return new ControlPlaneOperatorProfile(
                AdminId: "install-bootstrap",
                DisplayName: "Install Bootstrap",
                Persisted: false,
                CreatedAt: null,
                LastLoginAt: null);
        }

        var store = await CreateStoreAsync(cancellationToken);
        var admin = await store.GetControlAdminByIdAsync(adminId, cancellationToken);
        return admin is null
            ? null
            : new ControlPlaneOperatorProfile(
                AdminId: admin.AdminId,
                DisplayName: admin.DisplayName,
                Persisted: true,
                CreatedAt: admin.CreatedAt,
                LastLoginAt: admin.LastLoginAt);
    }

    public async Task<ControlPlaneAuthenticatedAgent?> AuthenticateAgentAsync(string agentId, string? providedKey, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(providedKey))
        {
            return null;
        }

        var store = await CreateStoreAsync(cancellationToken);
        var agent = await FindAgentByIdAsync(store, agentId, cancellationToken);
        if (agent is null || string.IsNullOrWhiteSpace(agent.Value.Group.AgentApiKeyHash))
        {
            return null;
        }

        if (!VerifySecretHash(agent.Value.Group.AgentApiKeyHash, HashSecret(providedKey.Trim())))
        {
            return null;
        }

        return new ControlPlaneAuthenticatedAgent(
            agent.Value.Group.AgentId ?? agent.Value.Group.Folder,
            agent.Value.Jid,
            agent.Value.Group.Name,
            agent.Value.Group.Folder,
            agent.Value.Group.ParentFolder,
            agent.Value.Group.IsEphemeral);
    }

    public async Task<ControlPlaneAgentConfigSnapshot?> GetAgentConfigAsync(string agentId, CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var resolved = await FindAgentByIdAsync(store, agentId, cancellationToken);
        if (resolved is null)
        {
            return null;
        }

        var group = resolved.Value.Group;
        var state = new ControlPlaneStateService(rootPath);
        var runtime = await state.GetRuntimeAsync(cancellationToken);
        var resolvedConfig = ContainerExecutionConfig
            .FromEnvironment(rootPath)
            .ApplyOverrides(ContainerExecutionConfig.ParseOverrides(group.ContainerConfigJson));

        return new ControlPlaneAgentConfigSnapshot(
            AgentId: group.AgentId ?? group.Folder,
            Jid: resolved.Value.Jid,
            Name: group.Name,
            Folder: group.Folder,
            ParentFolder: group.ParentFolder,
            IsEphemeral: group.IsEphemeral,
            TriggerPattern: group.TriggerPattern,
            RequiresTrigger: group.RequiresTrigger,
            CurrentRuntimeSessionId: (await state.GetAgentsAsync(cancellationToken)).FirstOrDefault(item => string.Equals(item.AgentId, group.AgentId ?? group.Folder, StringComparison.Ordinal))?.CurrentRuntimeSessionId,
            Runtime: new ControlPlaneAgentRuntimeConfig(
                Engine: resolvedConfig.Runtime.Engine ?? runtime.Engine,
                Model: resolvedConfig.Runtime.Model ?? runtime.Model,
                ReasoningEffort: resolvedConfig.Runtime.ReasoningEffort ?? runtime.ReasoningEffort,
                BotRuntimeImage: resolvedConfig.Runtime.BotRuntimeImage ?? runtime.BotRuntimeImage,
                CredentialStatus: runtime.CredentialStatus,
                AllowedPermissions: resolvedConfig.Runtime.PermissionPolicy.AllowedPermissionKinds(),
                AllowedAgentTools: resolvedConfig.Runtime.ToolPolicy.NormalizedAllowedToolIds,
                AvailableAgentTools: [.. AgentToolCatalog.All.Select(static definition => new ControlPlaneAgentToolSummary(
                    definition.Id,
                    definition.DisplayName,
                    definition.Description,
                    definition.SupportsSubAgents,
                    definition.SupportsTaskScheduling))],
                AllowedChannels: resolvedConfig.Runtime.ChannelPolicy.NormalizedAllowedChannelIds,
                DefaultTargetJid: resolvedConfig.Runtime.ChannelPolicy.DefaultTargetJid,
                AllowCrossChannelResponses: resolvedConfig.Runtime.ChannelPolicy.AllowCrossChannelResponses,
                OverrideSource: string.IsNullOrWhiteSpace(group.ContainerConfigJson) ? "default" : "group-override"),
            GeneratedAt: DateTimeOffset.UtcNow);
    }

    public async Task<ControlPlaneActionResult<ControlPlaneAgentConfigSnapshot>> UpdateAgentRuntimeConfigAsync(
        string agentId,
        ControlPlaneAgentRuntimeConfigUpdate update,
        CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var resolved = await FindAgentByIdAsync(store, agentId, cancellationToken);
        if (resolved is null)
        {
            return ControlPlaneActionResult<ControlPlaneAgentConfigSnapshot>.CreateNotFound($"agent '{agentId}' was not found.");
        }

        var channelIds = (await ChannelManifestLoader.LoadAsync(rootPath))
            .Select(static manifest => manifest.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var normalizedPermissions = NormalizePermissionKinds(update.AllowedPermissions);
        var invalidPermissions = normalizedPermissions.Where(static value => string.IsNullOrWhiteSpace(value)).ToArray();
        if (invalidPermissions.Length > 0)
        {
            return ControlPlaneActionResult<ControlPlaneAgentConfigSnapshot>.CreateFailure("One or more runtime permissions are invalid.");
        }

        var normalizedTools = AgentToolCatalog.NormalizeToolIds(update.AllowedAgentTools);
        var normalizedChannels = NormalizeChannelIds(update.AllowedChannels);
        var invalidChannels = normalizedChannels.Where(channelId => !channelIds.Contains(channelId)).ToArray();
        if (invalidChannels.Length > 0)
        {
            return ControlPlaneActionResult<ControlPlaneAgentConfigSnapshot>.CreateFailure($"Unknown channel ids: {string.Join(", ", invalidChannels)}.");
        }

        var existingOverrides = ContainerExecutionConfig.ParseOverrides(resolved.Value.Group.ContainerConfigJson)
            ?? new ContainerExecutionOverrides(null, null, null, null);
        var runtimeOverrides = existingOverrides.Runtime ?? new RuntimeExecutionOverrides(null, null, null, null, null, null, null);
        var updatedOverrides = existingOverrides with
        {
            Runtime = runtimeOverrides with
            {
                Engine = update.Engine,
                Model = update.Model,
                BotRuntimeImage = update.BotRuntimeImage,
                ReasoningEffort = ContainerExecutionConfig.NormalizeReasoningEffort(update.ReasoningEffort),
                Permissions = BuildPermissionOverrides(normalizedPermissions),
                Tools = new AgentToolPolicyOverrides(null, [.. normalizedTools]),
                Channels = new AgentChannelPolicyOverrides([.. normalizedChannels], NormalizeString(update.DefaultTargetJid), update.AllowCrossChannelResponses)
            }
        };

        var updatedGroup = resolved.Value.Group with
        {
            ContainerConfigJson = ContainerExecutionConfig.SerializeOverrides(updatedOverrides)
        };

        await store.SetRegisteredGroupAsync(resolved.Value.Jid, updatedGroup, cancellationToken);
        var snapshot = await GetAgentConfigAsync(agentId, cancellationToken);
        return ControlPlaneActionResult<ControlPlaneAgentConfigSnapshot>.CreateSuccess(snapshot!, $"updated runtime config for {updatedGroup.Name}");
    }

    public async Task<ControlPlaneActionResult<ControlPlaneHeartbeatReceipt>> RecordHeartbeatAsync(
        string agentId,
        string status,
        string? details,
        string? runtimeSessionId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return ControlPlaneActionResult<ControlPlaneHeartbeatReceipt>.CreateFailure("heartbeat status is required.");
        }

        var store = await CreateStoreAsync(cancellationToken);
        var agent = await FindAgentByIdAsync(store, agentId, cancellationToken);
        if (agent is null)
        {
            return ControlPlaneActionResult<ControlPlaneHeartbeatReceipt>.CreateNotFound($"agent '{agentId}' was not found.");
        }

        var detailsJson = JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["details"] = details,
            ["runtimeSessionId"] = runtimeSessionId
        });

        var updated = agent.Value.Group with
        {
            LastHeartbeatAt = DateTimeOffset.UtcNow,
            LastHeartbeatStatus = status.Trim(),
            LastHeartbeatDetailsJson = detailsJson
        };

        await store.SetRegisteredGroupAsync(agent.Value.Jid, updated, cancellationToken);

        return ControlPlaneActionResult<ControlPlaneHeartbeatReceipt>.CreateSuccess(
            new ControlPlaneHeartbeatReceipt(updated.AgentId ?? updated.Folder, updated.LastHeartbeatAt!.Value, updated.LastHeartbeatStatus!),
            "heartbeat recorded.");
    }

    private async Task<SqliteNetbotStore> CreateStoreAsync(CancellationToken cancellationToken)
    {
        var store = new SqliteNetbotStore(rootPath);
        await store.InitializeAsync(cancellationToken);
        return store;
    }

    private static async Task<(string Jid, RegisteredGroup Group)?> FindAgentByIdAsync(SqliteNetbotStore store, string agentId, CancellationToken cancellationToken)
    {
        var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);
        foreach (var pair in groups)
        {
            if (string.Equals(pair.Value.AgentId ?? pair.Value.Folder, agentId, StringComparison.Ordinal))
            {
                return (pair.Key, pair.Value);
            }
        }

        return null;
    }

    private static string GenerateAdminId(string displayName)
    {
        var slug = new string(displayName.Trim().ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
        if (string.IsNullOrWhiteSpace(slug))
        {
            slug = "admin";
        }

        return $"admin-{slug}-{Guid.NewGuid():N}";
    }

    private static string GenerateSecretToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string HashSecret(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static bool VerifySecret(string expected, string provided)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expected.Trim());
        var providedBytes = Encoding.UTF8.GetBytes(provided.Trim());
        return expectedBytes.Length == providedBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    private static bool VerifySecretHash(string expectedHash, string providedHash)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expectedHash.Trim());
        var providedBytes = Encoding.UTF8.GetBytes(providedHash.Trim());
        return expectedBytes.Length == providedBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    private static RuntimePermissionPolicy DefaultPermissionPolicy()
    {
        return new RuntimePermissionPolicy(
            AllowRead: ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_READ")) ?? true,
            AllowWrite: ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_WRITE")) ?? true,
            AllowShell: ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_SHELL")) ?? true,
            AllowUrl: ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_URL")) ?? true,
            AllowMcp: ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_MCP")) ?? true,
            AllowCustomTools: ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_CUSTOM_TOOLS")) ?? true);
    }

    private static RuntimePermissionPolicy ApplyPermissionOverrides(RuntimePermissionPolicy baseline, RuntimePermissionPolicyOverrides? overrides)
    {
        if (overrides is null)
        {
            return baseline;
        }

        return baseline with
        {
            AllowRead = overrides.AllowRead ?? baseline.AllowRead,
            AllowWrite = overrides.AllowWrite ?? baseline.AllowWrite,
            AllowShell = overrides.AllowShell ?? baseline.AllowShell,
            AllowUrl = overrides.AllowUrl ?? baseline.AllowUrl,
            AllowMcp = overrides.AllowMcp ?? baseline.AllowMcp,
            AllowCustomTools = overrides.AllowCustomTools ?? baseline.AllowCustomTools
        };
    }

    private static IReadOnlyList<string> NormalizePermissionKinds(IReadOnlyList<string>? permissions)
    {
        if (permissions is null)
        {
            return [];
        }

        return permissions
            .Select(RuntimePermissionKinds.Normalize)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static value => value, StringComparer.Ordinal)
            .ToArray();
    }

    private static IReadOnlyList<string> NormalizeChannelIds(IReadOnlyList<string>? channelIds)
    {
        if (channelIds is null)
        {
            return [];
        }

        return channelIds
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static netbot.App.RuntimePermissionOverrides BuildPermissionOverrides(IReadOnlyList<string> normalizedPermissions)
    {
        var set = normalizedPermissions.ToHashSet(StringComparer.Ordinal);
        return new netbot.App.RuntimePermissionOverrides(
            AllowRead: set.Contains(RuntimePermissionKinds.Read),
            AllowWrite: set.Contains(RuntimePermissionKinds.Write),
            AllowShell: set.Contains(RuntimePermissionKinds.Shell),
            AllowUrl: set.Contains(RuntimePermissionKinds.Url),
            AllowMcp: set.Contains(RuntimePermissionKinds.Mcp),
            AllowCustomTools: set.Contains(RuntimePermissionKinds.CustomTool));
    }

    private static string? NormalizeString(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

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
}

public sealed record ControlPlaneSetupStatus(bool NeedsBootstrap, int AdminCount, bool InstallBootstrapConfigured);

public sealed record ControlPlaneBootstrappedAdmin(string AdminId, string DisplayName, string BootstrapToken, DateTimeOffset CreatedAt);

public sealed record ControlPlaneAuthenticatedOperator(string Subject, string DisplayName, bool Persisted);

public sealed record ControlPlaneAgentAccessKey(string AgentId, string AgentName, string AccessKey, DateTimeOffset IssuedAt);

public sealed record ControlPlaneAgentAccessKeyRevocation(string AgentId, string AgentName, DateTimeOffset RevokedAt);

public sealed record ControlPlaneRotatedAdminToken(string AdminId, string DisplayName, string BootstrapToken, DateTimeOffset RotatedAt);

public sealed record ControlPlaneOperatorProfile(string AdminId, string DisplayName, bool Persisted, DateTimeOffset? CreatedAt, DateTimeOffset? LastLoginAt);

public sealed record ControlPlaneAuthenticatedAgent(string AgentId, string Jid, string Name, string Folder, string? ParentFolder, bool IsEphemeral);

public sealed record ControlPlaneAgentConfigSnapshot(
    string AgentId,
    string Jid,
    string Name,
    string Folder,
    string? ParentFolder,
    bool IsEphemeral,
    string TriggerPattern,
    bool RequiresTrigger,
    string? CurrentRuntimeSessionId,
    ControlPlaneAgentRuntimeConfig Runtime,
    DateTimeOffset GeneratedAt);

public sealed record ControlPlaneAgentRuntimeConfig(
    string Engine,
    string? Model,
    string? ReasoningEffort,
    string? BotRuntimeImage,
    string CredentialStatus,
    IReadOnlyList<string> AllowedPermissions,
    IReadOnlyList<string> AllowedAgentTools,
    IReadOnlyList<ControlPlaneAgentToolSummary> AvailableAgentTools,
    IReadOnlyList<string> AllowedChannels,
    string? DefaultTargetJid,
    bool AllowCrossChannelResponses,
    string OverrideSource);

public sealed record ControlPlaneAgentToolSummary(
    string Id,
    string DisplayName,
    string Description,
    bool SupportsSubAgents,
    bool SupportsTaskScheduling);

public sealed record ControlPlaneAgentRuntimeConfigUpdate(
    string? Engine,
    string? Model,
    string? ReasoningEffort,
    string? BotRuntimeImage,
    IReadOnlyList<string> AllowedPermissions,
    IReadOnlyList<string> AllowedAgentTools,
    IReadOnlyList<string> AllowedChannels,
    string? DefaultTargetJid,
    bool AllowCrossChannelResponses);

public sealed record ControlPlaneHeartbeatReceipt(string AgentId, DateTimeOffset ReceivedAt, string Status);