using netbot.Core.Channels;
using netbot.Core.Storage;
using netbot.Infrastructure.Channels;
using netbot.Infrastructure.Storage;

namespace netbot.Infrastructure.Tests;

public sealed class ChannelPersistenceBridgeTests
{
    [Fact]
    public async Task IngestInboundMessagesAsync_PersistsMessagesAndChats()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var channel = new FakeIngestingChannel(
                new[]
                {
                    new NewMessage("m1", "g1@g.us", "u1", "User", "hello", DateTimeOffset.Parse("2026-02-16T00:00:00Z"), false, false)
                },
                new[]
                {
                    new ChannelGroupMetadata("g1@g.us", "Group One")
                });

            var bridge = new ChannelPersistenceBridge(channel, store);
            var newest = await bridge.IngestInboundMessagesAsync(null);
            await bridge.SyncGroupMetadataAsync();

            Assert.Equal(DateTimeOffset.Parse("2026-02-16T00:00:00Z"), newest);

            var chats = await store.GetAllChatsAsync();
            Assert.Single(chats);
            Assert.Equal("g1@g.us", chats[0].Jid);
            Assert.Equal("Group One", chats[0].Name);

            var (messages, _) = await store.GetNewMessagesAsync(new[] { "g1@g.us" }, null);
            Assert.Single(messages);
            Assert.Equal("hello", messages[0].Content);
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-channel-bridge-tests", Guid.NewGuid().ToString("N"));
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

    private sealed class FakeIngestingChannel : IChannel, IInboundMessageChannel, IGroupMetadataChannel
    {
        private readonly IReadOnlyList<NewMessage> messages;
        private readonly IReadOnlyList<ChannelGroupMetadata> groups;

        public FakeIngestingChannel(IReadOnlyList<NewMessage> messages, IReadOnlyList<ChannelGroupMetadata> groups)
        {
            this.messages = messages;
            this.groups = groups;
        }

        public string Name => "fake";

        public bool IsConnected => true;

        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public bool OwnsJid(string jid)
        {
            return jid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase);
        }

        public Task SendMessageAsync(string jid, string text, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task SetTypingAsync(string jid, bool isTyping, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<NewMessage>> PullMessagesAsync(DateTimeOffset? since, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(messages);
        }

        public Task<IReadOnlyList<ChannelGroupMetadata>> PullGroupMetadataAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(groups);
        }
    }
}
