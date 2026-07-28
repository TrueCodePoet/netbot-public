namespace netbot.Core.Runtime;

public interface IRuntimeCapabilityProfileResolver
{
    Task<RuntimeCapabilityProfile> ResolveAsync(string? groupFolder, CancellationToken cancellationToken = default);
}