namespace netbot.Core.Containers;

public interface IContainerRunner
{
    Task<ContainerRunResult> RunAsync(ContainerRunRequest request, CancellationToken cancellationToken = default);
}
