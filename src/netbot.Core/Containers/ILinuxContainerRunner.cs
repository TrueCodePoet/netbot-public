namespace netbot.Core.Containers;

public interface ILinuxContainerRunner
{
    Task<ContainerRunResult> RunAsync(LinuxContainerRunRequest request, CancellationToken cancellationToken = default);
}
