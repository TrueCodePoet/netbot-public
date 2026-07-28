namespace netbot.Core.Channels;

/// <summary>
/// Manages the lifecycle of channel skill containers: discovery, image preparation,
/// start, liveness monitoring, restart, and graceful shutdown.
/// </summary>
public interface IChannelServiceManager
{
    /// <summary>All loaded channel manifests (active and disabled).</summary>
    IReadOnlyList<ChannelManifest> Manifests { get; }

    /// <summary>
    /// Starts all enabled channel containers. A channel is enabled when all required
    /// env vars declared in its manifest are present in the host environment.
    /// </summary>
    Task StartAllAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks the liveness of all running channel containers and restarts any that
    /// have exited unexpectedly, subject to the manifest restart policy and maxRestarts.
    /// Call this once per run-loop iteration.
    /// </summary>
    Task MonitorAsync(CancellationToken cancellationToken = default);

    /// <summary>Gracefully stops all running channel containers.</summary>
    Task StopAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the current runtime status of every channel.</summary>
    IReadOnlyList<ChannelServiceStatus> GetStatuses();

    /// <summary>Reads the latest status report written by a channel container, if available.</summary>
    Task<ChannelStatusReport?> ReadChannelStatusReportAsync(string channelId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Probes the container runtime for every loaded manifest and updates in-memory state
    /// without starting any containers. Safe to call at any time for status reporting.
    /// </summary>
    Task RefreshStatusesAsync(CancellationToken cancellationToken = default);

    /// <summary>Starts a single channel container by channel ID.</summary>
    Task StartAsync(string channelId, CancellationToken cancellationToken = default);

    /// <summary>Stops a single channel container by channel ID.</summary>
    Task StopAsync(string channelId, CancellationToken cancellationToken = default);
}

public sealed record ChannelServiceStatus(
    string ChannelId,
    string ChannelName,
    ChannelServiceState State,
    int RestartCount,
    string? LastError,
    string? Detail,
    string? EndpointId = null,
    string? AccountId = null,
    string? BaseChannelId = null);

public enum ChannelServiceState
{
    /// <summary>Required env vars are missing; container will not be started.</summary>
    Disabled,

    /// <summary>Container start has been requested; not yet confirmed running.</summary>
    Starting,

    /// <summary>Container is running.</summary>
    Running,

    /// <summary>Container exited unexpectedly; attempting restart.</summary>
    Restarting,

    /// <summary>Max restarts exceeded or unrecoverable error.</summary>
    Failed,

    /// <summary>Container was stopped intentionally via StopAllAsync.</summary>
    Stopped
}
