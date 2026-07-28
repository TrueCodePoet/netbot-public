namespace netbot.Core.Channels;

public static class ChannelRuntimeInstanceId
{
    private const string Separator = "--";

    public static string Build(string channelId, string? endpointId = null)
    {
        var normalizedChannelId = (channelId ?? string.Empty).Trim();
        var normalizedEndpointId = (endpointId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedChannelId))
        {
            return string.Empty;
        }

        return string.IsNullOrWhiteSpace(normalizedEndpointId)
            ? normalizedChannelId
            : $"{normalizedChannelId}{Separator}{normalizedEndpointId}";
    }

    public static (string ChannelId, string? EndpointId) Parse(string runtimeInstanceId)
    {
        var value = (runtimeInstanceId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return (string.Empty, null);
        }

        var separatorIndex = value.IndexOf(Separator, StringComparison.Ordinal);
        if (separatorIndex < 0)
        {
            return (value, null);
        }

        var channelId = value[..separatorIndex];
        var endpointId = value[(separatorIndex + Separator.Length)..];
        return (channelId, string.IsNullOrWhiteSpace(endpointId) ? null : endpointId);
    }
}