using netbot.Core.Storage;

namespace netbot.App;

public interface IContainerExecutionConfigResolver
{
    Task<ContainerExecutionConfig> ResolveAsync(string? groupFolder, CancellationToken cancellationToken = default);
}

public sealed class ContainerExecutionConfigResolver : IContainerExecutionConfigResolver
{
    private readonly string rootPath;
    private readonly INetbotStore store;
    private readonly SemaphoreSlim cacheLock = new(1, 1);
    private DateTimeOffset cacheExpiresAt = DateTimeOffset.MinValue;
    private IReadOnlyDictionary<string, string?> cachedConfigs = new Dictionary<string, string?>(StringComparer.Ordinal);
    private readonly TimeSpan cacheTtl;

    public ContainerExecutionConfigResolver(string rootPath, INetbotStore store, TimeSpan? cacheTtl = null)
    {
        this.rootPath = rootPath;
        this.store = store;
        this.cacheTtl = cacheTtl ?? TimeSpan.FromSeconds(30);
    }

    public async Task<ContainerExecutionConfig> ResolveAsync(string? groupFolder, CancellationToken cancellationToken = default)
    {
        var config = ContainerExecutionConfig.FromEnvironment(rootPath);
        if (string.IsNullOrWhiteSpace(groupFolder))
        {
            return config;
        }

        var overrideJson = await GetGroupConfigJsonAsync(groupFolder, cancellationToken);
        var overrides = ContainerExecutionConfig.ParseOverrides(overrideJson);
        return config.ApplyOverrides(overrides);
    }

    private async Task<string?> GetGroupConfigJsonAsync(string groupFolder, CancellationToken cancellationToken)
    {
        if (DateTimeOffset.UtcNow < cacheExpiresAt && cachedConfigs.TryGetValue(groupFolder, out var cached))
        {
            return cached;
        }

        await cacheLock.WaitAsync(cancellationToken);
        try
        {
            if (DateTimeOffset.UtcNow < cacheExpiresAt && cachedConfigs.TryGetValue(groupFolder, out cached))
            {
                return cached;
            }

            var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);
            var updated = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var group in groups.Values)
            {
                if (!string.IsNullOrWhiteSpace(group.Folder))
                {
                    updated[group.Folder] = group.ContainerConfigJson;
                }
            }

            cachedConfigs = updated;
            cacheExpiresAt = DateTimeOffset.UtcNow.Add(cacheTtl);

            return cachedConfigs.TryGetValue(groupFolder, out var value) ? value : null;
        }
        finally
        {
            cacheLock.Release();
        }
    }
}
