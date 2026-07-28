using netbot.Core.Runtime;

namespace netbot.App;

public sealed class RuntimeCapabilityProfileResolver(IContainerExecutionConfigResolver configResolver) : IRuntimeCapabilityProfileResolver
{
    public async Task<RuntimeCapabilityProfile> ResolveAsync(string? groupFolder, CancellationToken cancellationToken = default)
    {
        var config = await configResolver.ResolveAsync(groupFolder, cancellationToken);
        return RuntimeCapabilityProfileFactory.Build(
            config.Runtime.Engine,
            config.Runtime.PermissionPolicy,
            config.Runtime.ToolPolicy,
            config.Runtime.ChannelPolicy);
    }
}