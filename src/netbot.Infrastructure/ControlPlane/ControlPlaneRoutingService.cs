using System.Text.Json;
using netbot.App;
using netbot.Core.Channels;
using netbot.Core.Storage;
using netbot.Infrastructure.Channels;
using netbot.Infrastructure.Storage;

namespace netbot.Infrastructure.ControlPlane;

public sealed class ControlPlaneRoutingService(string rootPath, ILocalSecureSecretStore secretStore)
{
    private readonly string rootPath = string.IsNullOrWhiteSpace(rootPath)
        ? Directory.GetCurrentDirectory()
        : rootPath;

    public async Task<IReadOnlyList<ControlPlaneChannelEndpointSnapshot>> GetChannelEndpointsAsync(CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        return (await store.GetChannelEndpointsAsync(cancellationToken))
            .Select(MapEndpoint)
            .ToArray();
    }

    public async Task<ControlPlaneChannelEndpointSnapshot?> GetChannelEndpointAsync(string endpointId, CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var endpoint = await store.GetChannelEndpointAsync(endpointId, cancellationToken);
        return endpoint is null ? null : MapEndpoint(endpoint);
    }

    public async Task<ControlPlaneActionResult<ControlPlaneChannelEndpointSnapshot>> UpsertChannelEndpointAsync(
        string endpointId,
        ControlPlaneChannelEndpointUpsert request,
        CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var manifests = await ChannelManifestLoader.LoadAsync(rootPath);
        var manifest = manifests.FirstOrDefault(item => string.Equals(item.Id, request.ChannelId, StringComparison.OrdinalIgnoreCase));
        if (manifest is null)
        {
            return ControlPlaneActionResult<ControlPlaneChannelEndpointSnapshot>.CreateFailure($"channel '{request.ChannelId}' was not found.");
        }

        var normalizedEndpointId = NormalizeRequired(endpointId, nameof(endpointId));
        if (string.IsNullOrWhiteSpace(normalizedEndpointId))
        {
            return ControlPlaneActionResult<ControlPlaneChannelEndpointSnapshot>.CreateFailure("endpoint id is required.");
        }

        var existing = await store.GetChannelEndpointAsync(normalizedEndpointId, cancellationToken);
        var settings = NormalizeDictionary(request.Settings);
        var requestedSecrets = NormalizeDictionary(request.SecretValues);
        var persistedSecretRefs = existing is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : ParseDictionary(existing.SecretBindingsJson);

        var validEnvNames = manifest.Env.Select(static item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in settings.Keys.Concat(requestedSecrets.Keys))
        {
            if (!validEnvNames.Contains(key))
            {
                return ControlPlaneActionResult<ControlPlaneChannelEndpointSnapshot>.CreateFailure($"env '{key}' is not declared by channel '{manifest.Id}'.");
            }
        }

        foreach (var secret in requestedSecrets)
        {
            var envSpec = manifest.Env.First(spec => string.Equals(spec.Name, secret.Key, StringComparison.OrdinalIgnoreCase));
            if (!envSpec.Secret)
            {
                return ControlPlaneActionResult<ControlPlaneChannelEndpointSnapshot>.CreateFailure($"env '{secret.Key}' is not marked secret in channel '{manifest.Id}'.");
            }

            persistedSecretRefs[secret.Key] = await secretStore.SetSecretAsync(persistedSecretRefs.GetValueOrDefault(secret.Key), secret.Value, cancellationToken);
        }

        var now = DateTimeOffset.UtcNow;
        var endpoint = new ChannelEndpoint(
            EndpointId: normalizedEndpointId,
            ChannelId: request.ChannelId.Trim(),
            DisplayName: NormalizeRequired(request.DisplayName, nameof(request.DisplayName)) ?? normalizedEndpointId,
            AccountId: NormalizeOptional(request.AccountId),
            Enabled: request.Enabled,
            SettingsJson: SerializeDictionary(settings),
            SecretBindingsJson: SerializeDictionary(persistedSecretRefs),
            CreatedAt: existing?.CreatedAt ?? now,
            UpdatedAt: now);

        await store.SetChannelEndpointAsync(endpoint, cancellationToken);
        return ControlPlaneActionResult<ControlPlaneChannelEndpointSnapshot>.CreateSuccess(MapEndpoint(endpoint), $"saved endpoint '{endpoint.EndpointId}'.");
    }

    public async Task<ControlPlaneActionResult<ControlPlaneDeletedEndpoint>> DeleteChannelEndpointAsync(string endpointId, CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var existing = await store.GetChannelEndpointAsync(endpointId, cancellationToken);
        if (existing is null)
        {
            return ControlPlaneActionResult<ControlPlaneDeletedEndpoint>.CreateNotFound($"endpoint '{endpointId}' was not found.");
        }

        await store.DeleteChannelEndpointAsync(endpointId, cancellationToken);
        return ControlPlaneActionResult<ControlPlaneDeletedEndpoint>.CreateSuccess(
            new ControlPlaneDeletedEndpoint(existing.EndpointId, existing.ChannelId, DateTimeOffset.UtcNow),
            $"deleted endpoint '{existing.EndpointId}'. Stored secrets were preserved.");
    }

    public async Task<IReadOnlyList<RouteBinding>> GetRouteBindingsAsync(CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        return await store.GetRouteBindingsAsync(cancellationToken);
    }

    public async Task<ControlPlaneActionResult<RouteBinding>> UpsertRouteBindingAsync(string bindingId, RouteBinding binding, CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);
        var targetAgent = groups.Values.FirstOrDefault(group => string.Equals(group.AgentId ?? group.Folder, binding.AgentId, StringComparison.Ordinal));
        if (targetAgent is null)
        {
            return ControlPlaneActionResult<RouteBinding>.CreateFailure($"agent '{binding.AgentId}' was not found.");
        }

        if (!string.IsNullOrWhiteSpace(binding.InstanceId))
        {
            var endpointId = ChannelRuntimeInstanceId.Parse(binding.InstanceId).EndpointId;
            if (!string.IsNullOrWhiteSpace(endpointId))
            {
                var endpoint = await store.GetChannelEndpointAsync(endpointId, cancellationToken);
                if (endpoint is null)
                {
                    return ControlPlaneActionResult<RouteBinding>.CreateFailure($"endpoint '{endpointId}' was not found.");
                }
            }
        }

        var now = DateTimeOffset.UtcNow;
        var updated = binding with
        {
            BindingId = bindingId.Trim(),
            CreatedAt = binding.CreatedAt == default ? now : binding.CreatedAt,
            UpdatedAt = now
        };

        await store.SetRouteBindingAsync(updated, cancellationToken);
        return ControlPlaneActionResult<RouteBinding>.CreateSuccess(updated, $"saved route binding '{updated.BindingId}'.");
    }

    public async Task<ControlPlaneActionResult<ControlPlaneDeletedRouteBinding>> DeleteRouteBindingAsync(string bindingId, CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var existing = await store.GetRouteBindingAsync(bindingId, cancellationToken);
        if (existing is null)
        {
            return ControlPlaneActionResult<ControlPlaneDeletedRouteBinding>.CreateNotFound($"route binding '{bindingId}' was not found.");
        }

        await store.DeleteRouteBindingAsync(bindingId, cancellationToken);
        return ControlPlaneActionResult<ControlPlaneDeletedRouteBinding>.CreateSuccess(
            new ControlPlaneDeletedRouteBinding(existing.BindingId, DateTimeOffset.UtcNow),
            $"deleted route binding '{existing.BindingId}'.");
    }

    public async Task<IReadOnlyList<AgentLinkPolicy>> GetAgentLinkPoliciesAsync(CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        return await store.GetAgentLinkPoliciesAsync(cancellationToken);
    }

    public async Task<ControlPlaneActionResult<AgentLinkPolicy>> UpsertAgentLinkPolicyAsync(AgentLinkPolicy policy, CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);
        var knownAgentIds = groups.Values.Select(group => group.AgentId ?? group.Folder).ToHashSet(StringComparer.Ordinal);
        if (!knownAgentIds.Contains(policy.SourceAgentId))
        {
            return ControlPlaneActionResult<AgentLinkPolicy>.CreateFailure($"agent '{policy.SourceAgentId}' was not found.");
        }

        if (!knownAgentIds.Contains(policy.TargetAgentId))
        {
            return ControlPlaneActionResult<AgentLinkPolicy>.CreateFailure($"agent '{policy.TargetAgentId}' was not found.");
        }

        var now = DateTimeOffset.UtcNow;
        var updated = policy with
        {
            CreatedAt = policy.CreatedAt == default ? now : policy.CreatedAt,
            UpdatedAt = now
        };

        await store.SetAgentLinkPolicyAsync(updated, cancellationToken);
        return ControlPlaneActionResult<AgentLinkPolicy>.CreateSuccess(updated, $"saved link policy {updated.SourceAgentId} -> {updated.TargetAgentId}.");
    }

    public async Task<ControlPlaneActionResult<ControlPlaneDeletedAgentLinkPolicy>> DeleteAgentLinkPolicyAsync(string sourceAgentId, string targetAgentId, CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var existing = await store.GetAgentLinkPolicyAsync(sourceAgentId, targetAgentId, cancellationToken);
        if (existing is null)
        {
            return ControlPlaneActionResult<ControlPlaneDeletedAgentLinkPolicy>.CreateNotFound($"agent link policy '{sourceAgentId}' -> '{targetAgentId}' was not found.");
        }

        await store.DeleteAgentLinkPolicyAsync(sourceAgentId, targetAgentId, cancellationToken);
        return ControlPlaneActionResult<ControlPlaneDeletedAgentLinkPolicy>.CreateSuccess(
            new ControlPlaneDeletedAgentLinkPolicy(sourceAgentId, targetAgentId, DateTimeOffset.UtcNow),
            $"deleted link policy {sourceAgentId} -> {targetAgentId}.");
    }

    private async Task<SqliteNetbotStore> CreateStoreAsync(CancellationToken cancellationToken)
    {
        var store = new SqliteNetbotStore(rootPath);
        await store.InitializeAsync(cancellationToken);
        return store;
    }

    private static ControlPlaneChannelEndpointSnapshot MapEndpoint(ChannelEndpoint endpoint)
    {
        var settings = ParseDictionary(endpoint.SettingsJson);
        var secretRefs = ParseDictionary(endpoint.SecretBindingsJson);
        return new ControlPlaneChannelEndpointSnapshot(
            endpoint.EndpointId,
            endpoint.ChannelId,
            endpoint.DisplayName,
            endpoint.AccountId,
            endpoint.Enabled,
            settings,
            secretRefs,
            endpoint.CreatedAt,
            endpoint.UpdatedAt);
    }

    private static Dictionary<string, string> ParseDictionary(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static Dictionary<string, string> NormalizeDictionary(IReadOnlyDictionary<string, string>? values)
        => values is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : values
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                .ToDictionary(pair => pair.Key.Trim(), pair => pair.Value.Trim(), StringComparer.OrdinalIgnoreCase);

    private static string? SerializeDictionary(IReadOnlyDictionary<string, string>? values)
        => values is null || values.Count == 0 ? null : JsonSerializer.Serialize(values);

    private static string? NormalizeRequired(string? value, string name)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record ControlPlaneChannelEndpointSnapshot(
    string EndpointId,
    string ChannelId,
    string DisplayName,
    string? AccountId,
    bool Enabled,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyDictionary<string, string> SecretRefs,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ControlPlaneChannelEndpointUpsert(
    string ChannelId,
    string DisplayName,
    string? AccountId,
    bool Enabled,
    IReadOnlyDictionary<string, string>? Settings,
    IReadOnlyDictionary<string, string>? SecretValues);

public sealed record ControlPlaneDeletedEndpoint(string EndpointId, string ChannelId, DateTimeOffset DeletedAt);

public sealed record ControlPlaneDeletedRouteBinding(string BindingId, DateTimeOffset DeletedAt);

public sealed record ControlPlaneDeletedAgentLinkPolicy(string SourceAgentId, string TargetAgentId, DateTimeOffset DeletedAt);