using System.Text.Json;
using netbot.Core.Storage;

namespace netbot.Infrastructure.ControlPlane;

public sealed class SystemHeartbeatRunner(
    INetbotStore store,
    IReadOnlyCollection<SystemHeartbeatProbe> probes,
    TimeSpan? interval = null)
{
    private readonly INetbotStore store = store;
    private readonly IReadOnlyCollection<SystemHeartbeatProbe> probes = probes;
    private readonly TimeSpan interval = interval ?? TimeSpan.FromSeconds(5);

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var probe in probes)
            {
                await store.UpsertSystemHeartbeatAsync(probe.CreateRecord(now), cancellationToken);
            }

            await Task.Delay(this.interval, cancellationToken);
        }
    }
}

public sealed class SystemHeartbeatProbe(string componentId, string componentType, string displayName)
{
    private readonly object gate = new();
    private string status = "starting";
    private string? detail = "Waiting for first update.";
    private DateTimeOffset lastSeenAt = DateTimeOffset.UtcNow;
    private DateTimeOffset? lastHealthyAt;
    private DateTimeOffset? nextExpectedAt;
    private string? metadataJson;

    public void Report(string nextStatus, string? nextDetail = null, DateTimeOffset? nextExpected = null, object? metadata = null)
    {
        lock (gate)
        {
            status = nextStatus;
            detail = nextDetail;
            lastSeenAt = DateTimeOffset.UtcNow;
            nextExpectedAt = nextExpected;
            metadataJson = metadata is null ? null : JsonSerializer.Serialize(metadata);
            if (string.Equals(nextStatus, "healthy", StringComparison.OrdinalIgnoreCase)
                || string.Equals(nextStatus, "running", StringComparison.OrdinalIgnoreCase))
            {
                lastHealthyAt = lastSeenAt;
            }
        }
    }

    public SystemHeartbeatRecord CreateRecord(DateTimeOffset now)
    {
        lock (gate)
        {
            return new SystemHeartbeatRecord(
                ComponentId: componentId,
                ComponentType: componentType,
                DisplayName: displayName,
                Status: status,
                Detail: detail,
                LastSeenAt: lastSeenAt == default ? now : lastSeenAt,
                LastHealthyAt: lastHealthyAt,
                NextExpectedAt: nextExpectedAt,
                MetadataJson: metadataJson);
        }
    }
}