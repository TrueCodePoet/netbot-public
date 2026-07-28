namespace netbot.Core.Storage;

public sealed record ChatInfo(
    string Jid,
    string Name,
    DateTimeOffset LastMessageTime
);