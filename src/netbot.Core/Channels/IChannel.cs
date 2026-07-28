namespace netbot.Core.Channels;

public interface IChannel
{
    string Name { get; }

    Task ConnectAsync(CancellationToken cancellationToken = default);

    Task DisconnectAsync(CancellationToken cancellationToken = default);

    bool IsConnected { get; }

    bool OwnsJid(string jid);

    Task SendMessageAsync(string jid, string text, CancellationToken cancellationToken = default);

    Task SetTypingAsync(string jid, bool isTyping, CancellationToken cancellationToken = default);
}

public interface IRouteScopedChannel
{
    IDisposable BeginOutboundRouteScope(string jid, string runtimeKey);
}