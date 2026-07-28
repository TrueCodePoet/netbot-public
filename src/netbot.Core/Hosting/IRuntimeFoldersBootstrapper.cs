namespace netbot.Core.Hosting;

public interface IRuntimeFoldersBootstrapper
{
    Task EnsureAsync(RuntimeFoldersOptions options, CancellationToken cancellationToken = default);
}