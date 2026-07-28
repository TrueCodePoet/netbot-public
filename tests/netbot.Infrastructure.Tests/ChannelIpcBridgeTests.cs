using System.Text.Json;
using netbot.Core.Channels;
using netbot.Infrastructure.Channels;
using netbot.Infrastructure.Storage;

namespace netbot.Infrastructure.Tests;

public sealed class ChannelIpcBridgeTests
{
    [Fact]
    public async Task PublishAssetAsync_RemovesStagedAssetAfterReceipt()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var bridge = new ChannelIpcBridge(root, new FakeChannelServiceManager(CreateManifest()), store);
            var sourcePath = Path.Combine(root, "source.png");
            await File.WriteAllTextAsync(sourcePath, "image-data");

            await bridge.PublishAssetAsync(
                "alpha@g.us",
                new ChannelOutboundAsset("image", sourcePath, "source.png", "image/png"),
                "caption",
                new ChannelFallbackPolicy(false, true, "Generated file: {name}"));

            var markerPath = Directory.EnumerateFiles(GetPendingDir(root), "*.json").Single();
            var actionId = Path.GetFileNameWithoutExtension(markerPath);
            var assetPath = Directory.EnumerateDirectories(GetAssetRoot(root)).Single(path => !path.EndsWith(".pending", StringComparison.OrdinalIgnoreCase));
            var receiptPath = Path.Combine(GetReceiptsDir(root), "receipt.json");
            Directory.CreateDirectory(GetReceiptsDir(root));
            await File.WriteAllTextAsync(receiptPath, JsonSerializer.Serialize(new ChannelDeliveryReceipt(
                Protocol: "2",
                Kind: "receipt",
                Type: "delivery",
                Id: "receipt-1",
                ChannelId: "discord-ts",
                InstanceId: "discord-ts",
                ChatJid: "alpha@g.us",
                ActionId: actionId,
                Result: "delivered",
                ChannelMessageId: "msg-1",
                FallbackMode: null,
                Timestamp: DateTimeOffset.UtcNow)));

            await bridge.PullMessagesAsync(null);

            Assert.False(File.Exists(markerPath));
            Assert.False(Directory.Exists(assetPath));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task PullMessagesAsync_RemovesExpiredStagedAssetsWithoutReceipt()
    {
        var root = CreateRoot();
        var previousRetention = Environment.GetEnvironmentVariable("NETBOT_CHANNEL_ASSET_RETENTION_MINUTES");
        Environment.SetEnvironmentVariable("NETBOT_CHANNEL_ASSET_RETENTION_MINUTES", "1");

        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var bridge = new ChannelIpcBridge(root, new FakeChannelServiceManager(CreateManifest()), store);
            var sourcePath = Path.Combine(root, "source.pdf");
            await File.WriteAllTextAsync(sourcePath, "file-data");

            await bridge.PublishAssetAsync(
                "alpha@g.us",
                new ChannelOutboundAsset("file", sourcePath, "source.pdf", "application/pdf"),
                "caption",
                new ChannelFallbackPolicy(false, true, "Generated file: {name}"));

            var markerPath = Directory.EnumerateFiles(GetPendingDir(root), "*.json").Single();
            var assetPath = Directory.EnumerateDirectories(GetAssetRoot(root)).Single(path => !path.EndsWith(".pending", StringComparison.OrdinalIgnoreCase));
            File.SetLastWriteTimeUtc(markerPath, DateTime.UtcNow.AddMinutes(-5));

            await bridge.PullMessagesAsync(null);

            Assert.False(File.Exists(markerPath));
            Assert.False(Directory.Exists(assetPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("NETBOT_CHANNEL_ASSET_RETENTION_MINUTES", previousRetention);
            Cleanup(root);
        }
    }

    [Fact]
    public async Task SendMessageAsync_UsesScopedRuntimeForSharedChat()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var bridge = new ChannelIpcBridge(root, new FakeChannelServiceManager(CreateManifest()), store);

            using (bridge.BeginOutboundRouteScope("ops@discord-ts", "discord-ts--jarvis"))
            {
                await bridge.SendMessageAsync("ops@discord-ts", "hello jarvis");
            }

            var outboundDir = Path.Combine(root, "data", "ipc", "channels", "discord-ts--jarvis", "outbound");
            Assert.True(Directory.Exists(outboundDir));
            var outboundFile = Directory.EnumerateFiles(outboundDir, "*.json").Single();
            var envelope = JsonSerializer.Deserialize<ChannelV2Envelope>(
                await File.ReadAllTextAsync(outboundFile),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(envelope);
            Assert.Equal("discord-ts--jarvis", envelope!.InstanceId);
            Assert.Equal("ops@discord-ts", envelope.ChatJid);
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static ChannelManifest CreateManifest()
    {
        return new ChannelManifest(
            Id: "discord-ts",
            Name: "Discord",
            Description: null,
            Version: "1.0.0",
            Image: null,
            Dockerfile: null,
            AutoBuild: false,
            AutoPull: false,
            RestartPolicy: "never",
            MaxRestarts: 0,
            IpcProtocolVersion: "2",
            Env: [],
            Mounts: [],
            OwnsJidPatterns: ["@g.us"],
            Capabilities: [ChannelCapability.OutboundAssetImage, ChannelCapability.OutboundAssetFile],
            Ports: []);
    }

    private static string GetReceiptsDir(string root)
        => Path.Combine(root, "data", "ipc", "channels", "discord-ts", "receipts");

    private static string GetAssetRoot(string root)
        => Path.Combine(root, "data", "ipc", "channels", "discord-ts", "assets", "outbound");

    private static string GetPendingDir(string root)
        => Path.Combine(GetAssetRoot(root), ".pending");

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-channel-ipc-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FakeChannelServiceManager(ChannelManifest manifest) : IChannelServiceManager
    {
        public IReadOnlyList<ChannelManifest> Manifests { get; } = [manifest];

        public Task StartAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task MonitorAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public IReadOnlyList<ChannelServiceStatus> GetStatuses()
            => [new ChannelServiceStatus(manifest.Id, manifest.Name, ChannelServiceState.Running, 0, null, null)];

        public Task<ChannelStatusReport?> ReadChannelStatusReportAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<ChannelStatusReport?>(null);

        public Task RefreshStatusesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StartAsync(string channelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(string channelId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}