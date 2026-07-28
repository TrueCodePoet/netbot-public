using netbot.Core.Skills;
using netbot.Infrastructure.Skills;

namespace netbot.App;

public sealed class ConfigurableSkillExecutionEngine : ISkillExecutionEngine
{
    private readonly ISkillExecutionEngine hostEngine;
    private readonly ContainerizedSkillExecutionEngine containerEngine;
    private readonly IContainerExecutionConfigResolver configResolver;

    public ConfigurableSkillExecutionEngine(
        ISkillExecutionEngine hostEngine,
        ContainerizedSkillExecutionEngine containerEngine,
        IContainerExecutionConfigResolver configResolver)
    {
        this.hostEngine = hostEngine;
        this.containerEngine = containerEngine;
        this.configResolver = configResolver;
    }

    public async Task<SkillExecutionResult> ExecuteSkillAsync(SkillExecutionRequest request, CancellationToken cancellationToken = default)
    {
        var config = await configResolver.ResolveAsync(request.GroupFolder, cancellationToken);
        if (config.SkillMode == SkillExecutionMode.Container)
        {
            var image = config.ResolveSkillImage(request.Script.Runtime);
            if (string.IsNullOrWhiteSpace(image))
            {
                throw new InvalidOperationException("Skill container image is required for container execution.");
            }

            var containerConfig = new SkillContainerExecutionConfig(
                Image: image,
                DockerfilePath: config.SkillImages.DockerfilePath,
                ContextPath: config.SkillImages.ContextPath,
                AutoBuild: config.AutoBuild,
                AutoPull: config.AutoPull);

            return await containerEngine.ExecuteSkillAsync(request, containerConfig, cancellationToken);
        }

        return await hostEngine.ExecuteSkillAsync(request, cancellationToken);
    }

    public IReadOnlyCollection<ScriptRuntimeKind> GetSupportedRuntimes()
    {
        return hostEngine.GetSupportedRuntimes();
    }
}
