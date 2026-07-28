using netbot.Core.Channels;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace netbot.Channels.WhatsApp;

public sealed class WhatsAppChannel : IChannel, IInboundMessageChannel, IGroupMetadataChannel
{
    private readonly HttpClient httpClient;
    private readonly Uri sendWebhookUrl;
    private readonly Uri? typingWebhookUrl;
    private readonly Uri? inboundWebhookUrl;
    private readonly Uri? groupsWebhookUrl;
    private readonly string? bearerToken;
    private bool connected;

    public WhatsAppChannel(HttpClient? httpClient = null)
    {
        this.httpClient = httpClient ?? new HttpClient();
        sendWebhookUrl = ReadRequiredWebhook("NETBOT_WHATSAPP_WEBHOOK_URL");
        typingWebhookUrl = ReadOptionalWebhook("NETBOT_WHATSAPP_TYPING_WEBHOOK_URL");
        inboundWebhookUrl = ReadOptionalWebhook("NETBOT_WHATSAPP_INBOUND_WEBHOOK_URL");
        groupsWebhookUrl = ReadOptionalWebhook("NETBOT_WHATSAPP_GROUPS_WEBHOOK_URL");
        bearerToken = Environment.GetEnvironmentVariable("NETBOT_WHATSAPP_BEARER_TOKEN");
    }

    public string Name => "whatsapp";

    public bool IsConnected => connected;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, sendWebhookUrl);
        ApplyAuth(request);

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await SafeReadContentAsync(response, cancellationToken);
            throw new InvalidOperationException($"WhatsApp connect check failed ({(int)response.StatusCode}): {body}");
        }

        connected = true;
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        connected = false;
        return Task.CompletedTask;
    }

    public bool OwnsJid(string jid)
    {
        return jid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase)
            || jid.EndsWith("@s.whatsapp.net", StringComparison.OrdinalIgnoreCase);
    }

    public async Task SendMessageAsync(string jid, string text, CancellationToken cancellationToken = default)
    {
        await EnsureConnectedAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(jid))
        {
            throw new InvalidOperationException("jid is required");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("text is required");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, sendWebhookUrl)
        {
            Content = JsonContent.Create(new WhatsAppSendEnvelope(jid, text))
        };
        ApplyAuth(request);

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            connected = false;
            var body = await SafeReadContentAsync(response, cancellationToken);
            throw new InvalidOperationException($"WhatsApp send failed ({(int)response.StatusCode}): {body}");
        }
    }

    public async Task SetTypingAsync(string jid, bool isTyping, CancellationToken cancellationToken = default)
    {
        await EnsureConnectedAsync(cancellationToken);
        if (typingWebhookUrl is null)
        {
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, typingWebhookUrl)
        {
            Content = JsonContent.Create(new WhatsAppTypingEnvelope(jid, isTyping))
        };
        ApplyAuth(request);

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            connected = false;
            var body = await SafeReadContentAsync(response, cancellationToken);
            throw new InvalidOperationException($"WhatsApp typing update failed ({(int)response.StatusCode}): {body}");
        }
    }

    public async Task<IReadOnlyList<NewMessage>> PullMessagesAsync(DateTimeOffset? since, CancellationToken cancellationToken = default)
    {
        await EnsureConnectedAsync(cancellationToken);
        if (inboundWebhookUrl is null)
        {
            return Array.Empty<NewMessage>();
        }

        var requestUrl = BuildInboundUrl(inboundWebhookUrl, since);
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUrl);
        ApplyAuth(request);

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            connected = false;
            var body = await SafeReadContentAsync(response, cancellationToken);
            throw new InvalidOperationException($"WhatsApp inbound pull failed ({(int)response.StatusCode}): {body}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var payload = await JsonSerializer.DeserializeAsync<List<InboundMessageEnvelope>>(stream, JsonOptions, cancellationToken);
        if (payload is null)
        {
            return Array.Empty<NewMessage>();
        }

        return payload
            .Where(message => !string.IsNullOrWhiteSpace(message.Id)
                && !string.IsNullOrWhiteSpace(message.ChatJid)
                && !string.IsNullOrWhiteSpace(message.Content))
            .Select(message => new NewMessage(
                Id: message.Id!,
                ChatJid: message.ChatJid!,
                Sender: message.Sender ?? string.Empty,
                SenderName: message.SenderName ?? string.Empty,
                Content: message.Content!,
                Timestamp: message.Timestamp ?? DateTimeOffset.UtcNow,
                IsFromMe: message.IsFromMe,
                IsBotMessage: message.IsBotMessage))
            .ToArray();
    }

    public async Task<IReadOnlyList<ChannelGroupMetadata>> PullGroupMetadataAsync(CancellationToken cancellationToken = default)
    {
        await EnsureConnectedAsync(cancellationToken);
        if (groupsWebhookUrl is null)
        {
            return Array.Empty<ChannelGroupMetadata>();
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, groupsWebhookUrl);
        ApplyAuth(request);

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            connected = false;
            var body = await SafeReadContentAsync(response, cancellationToken);
            throw new InvalidOperationException($"WhatsApp group metadata pull failed ({(int)response.StatusCode}): {body}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var payload = await JsonSerializer.DeserializeAsync<List<GroupMetadataEnvelope>>(stream, JsonOptions, cancellationToken);
        if (payload is null)
        {
            return Array.Empty<ChannelGroupMetadata>();
        }

        return payload
            .Where(group => !string.IsNullOrWhiteSpace(group.Jid))
            .Select(group => new ChannelGroupMetadata(group.Jid!, string.IsNullOrWhiteSpace(group.Name) ? group.Jid! : group.Name))
            .ToArray();
    }

    private async Task EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (connected)
        {
            return;
        }

        await ConnectAsync(cancellationToken);
    }

    private void ApplyAuth(HttpRequestMessage request)
    {
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }
    }

    private static Uri ReadRequiredWebhook(string variableName)
    {
        var uri = ReadOptionalWebhook(variableName);
        return uri ?? throw new InvalidOperationException($"{variableName} is required and must be an absolute HTTP/HTTPS URL.");
    }

    private static Uri? ReadOptionalWebhook(string variableName)
    {
        var raw = Environment.GetEnvironmentVariable(variableName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException($"{variableName} must be an absolute HTTP/HTTPS URL.");
        }

        return uri;
    }

    private static Uri BuildInboundUrl(Uri baseUri, DateTimeOffset? since)
    {
        if (since is null)
        {
            return baseUri;
        }

        var separator = string.IsNullOrWhiteSpace(baseUri.Query) ? "?" : "&";
        return new Uri($"{baseUri}{separator}since={Uri.EscapeDataString(since.Value.ToString("O"))}", UriKind.Absolute);
    }

    private static async Task<string> SafeReadContentAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch
        {
            return "<unavailable>";
        }
    }

    private sealed record WhatsAppSendEnvelope(string Jid, string Text);

    private sealed record WhatsAppTypingEnvelope(string Jid, bool IsTyping);

    private sealed record InboundMessageEnvelope(
        string? Id,
        string? ChatJid,
        string? Sender,
        string? SenderName,
        string? Content,
        DateTimeOffset? Timestamp,
        bool IsFromMe,
        bool IsBotMessage);

    private sealed record GroupMetadataEnvelope(string? Jid, string? Name);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
}