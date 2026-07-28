namespace netbot.Infrastructure.Containers;

public interface IContainerImageManager
{
    Task EnsureImageAvailableAsync(
        string image,
        ContainerImageBuild? build,
        bool allowPull,
        bool allowBuild,
        CancellationToken cancellationToken = default);
}
