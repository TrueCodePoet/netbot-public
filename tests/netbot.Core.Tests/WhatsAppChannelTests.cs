using System.Net;
using System.Text;
using netbot.Channels.WhatsApp;

namespace netbot.Core.Tests;

public sealed class WhatsAppChannelTests
{
    [Fact]
    public async Task PullMessagesAsync_AutoReconnectsAfterExplicitDisconnect()
    {
        var previousSend = Environment.GetEnvironmentVariable("NETBOT_WHATSAPP_WEBHOOK_URL");
        var previousInbound = Environment.GetEnvironmentVariable("NETBOT_WHATSAPP_INBOUND_WEBHOOK_URL");
        Environment.SetEnvironmentVariable("NETBOT_WHATSAPP_WEBHOOK_URL", "https://wa.example/send");
        Environment.SetEnvironmentVariable("NETBOT_WHATSAPP_INBOUND_WEBHOOK_URL", "https://wa.example/inbound");

        try
        {
            var headCalls = 0;
            var handler = new StubHandler(request =>
            {
                if (request.Method == HttpMethod.Head)
                {
                    headCalls++;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                }

                if (request.Method == HttpMethod.Get && request.RequestUri!.AbsoluteUri.StartsWith("https://wa.example/inbound", StringComparison.Ordinal))
                {
                    const string body = "[{\"id\":\"m1\",\"chatJid\":\"g1@g.us\",\"sender\":\"u1\",\"senderName\":\"User\",\"content\":\"hello\",\"timestamp\":\"2026-02-16T00:00:00Z\",\"isFromMe\":false,\"isBotMessage\":false}]";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            var channel = new WhatsAppChannel(new HttpClient(handler));
            await channel.ConnectAsync();
            await channel.DisconnectAsync();

            var messages = await channel.PullMessagesAsync(null);
            Assert.Single(messages);
            Assert.True(channel.IsConnected);
            Assert.True(headCalls >= 2);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NETBOT_WHATSAPP_WEBHOOK_URL", previousSend);
            Environment.SetEnvironmentVariable("NETBOT_WHATSAPP_INBOUND_WEBHOOK_URL", previousInbound);
        }
    }

    [Fact]
    public async Task SendMessageAsync_FailureMarksChannelDisconnected()
    {
        var previousSend = Environment.GetEnvironmentVariable("NETBOT_WHATSAPP_WEBHOOK_URL");
        Environment.SetEnvironmentVariable("NETBOT_WHATSAPP_WEBHOOK_URL", "https://wa.example/send");

        try
        {
            var handler = new StubHandler(request =>
            {
                if (request.Method == HttpMethod.Head)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                }

                if (request.Method == HttpMethod.Post)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent("failed", Encoding.UTF8, "text/plain")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            var channel = new WhatsAppChannel(new HttpClient(handler));
            await channel.ConnectAsync();

            await Assert.ThrowsAsync<InvalidOperationException>(() => channel.SendMessageAsync("g1@g.us", "hello"));
            Assert.False(channel.IsConnected);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NETBOT_WHATSAPP_WEBHOOK_URL", previousSend);
        }
    }

    [Fact]
    public async Task PullMessagesAsync_ParsesInboundPayload()
    {
        var previousSend = Environment.GetEnvironmentVariable("NETBOT_WHATSAPP_WEBHOOK_URL");
        var previousInbound = Environment.GetEnvironmentVariable("NETBOT_WHATSAPP_INBOUND_WEBHOOK_URL");
        Environment.SetEnvironmentVariable("NETBOT_WHATSAPP_WEBHOOK_URL", "https://wa.example/send");
        Environment.SetEnvironmentVariable("NETBOT_WHATSAPP_INBOUND_WEBHOOK_URL", "https://wa.example/inbound");

        try
        {
            var handler = new StubHandler(request =>
            {
                if (request.Method == HttpMethod.Head)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                }

                if (request.Method == HttpMethod.Get && request.RequestUri!.AbsoluteUri.StartsWith("https://wa.example/inbound", StringComparison.Ordinal))
                {
                    const string body = "[{\"id\":\"m1\",\"chatJid\":\"g1@g.us\",\"sender\":\"u1\",\"senderName\":\"User\",\"content\":\"hello\",\"timestamp\":\"2026-02-16T00:00:00Z\",\"isFromMe\":false,\"isBotMessage\":false}]";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            var channel = new WhatsAppChannel(new HttpClient(handler));
            await channel.ConnectAsync();

            var messages = await channel.PullMessagesAsync(DateTimeOffset.Parse("2026-02-15T00:00:00Z"));
            Assert.Single(messages);
            Assert.Equal("m1", messages[0].Id);
            Assert.Equal("g1@g.us", messages[0].ChatJid);
            Assert.Equal("hello", messages[0].Content);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NETBOT_WHATSAPP_WEBHOOK_URL", previousSend);
            Environment.SetEnvironmentVariable("NETBOT_WHATSAPP_INBOUND_WEBHOOK_URL", previousInbound);
        }
    }

    [Fact]
    public async Task PullGroupMetadataAsync_ParsesGroupsPayload()
    {
        var previousSend = Environment.GetEnvironmentVariable("NETBOT_WHATSAPP_WEBHOOK_URL");
        var previousGroups = Environment.GetEnvironmentVariable("NETBOT_WHATSAPP_GROUPS_WEBHOOK_URL");
        Environment.SetEnvironmentVariable("NETBOT_WHATSAPP_WEBHOOK_URL", "https://wa.example/send");
        Environment.SetEnvironmentVariable("NETBOT_WHATSAPP_GROUPS_WEBHOOK_URL", "https://wa.example/groups");

        try
        {
            var handler = new StubHandler(request =>
            {
                if (request.Method == HttpMethod.Head)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                }

                if (request.Method == HttpMethod.Get && request.RequestUri!.AbsoluteUri == "https://wa.example/groups")
                {
                    const string body = "[{\"jid\":\"g1@g.us\",\"name\":\"Group One\"}]";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            var channel = new WhatsAppChannel(new HttpClient(handler));
            await channel.ConnectAsync();

            var groups = await channel.PullGroupMetadataAsync();
            Assert.Single(groups);
            Assert.Equal("g1@g.us", groups[0].Jid);
            Assert.Equal("Group One", groups[0].Name);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NETBOT_WHATSAPP_WEBHOOK_URL", previousSend);
            Environment.SetEnvironmentVariable("NETBOT_WHATSAPP_GROUPS_WEBHOOK_URL", previousGroups);
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> handler;

        public StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        {
            this.handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return handler(request);
        }
    }
}
