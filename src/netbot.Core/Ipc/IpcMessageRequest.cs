namespace netbot.Core.Ipc;

public sealed record IpcMessageRequest(string Type, string? ChatJid, string? Text);
