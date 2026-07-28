using netbot.Core.Containers;
using System.Text.Json;

namespace netbot.Infrastructure.Containers;

public sealed class ContainerOutputParser
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public IReadOnlyList<ContainerStreamEvent> ParseLines(IEnumerable<string> lines)
    {
        var events = new List<ContainerStreamEvent>();

        foreach (var rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine))
            {
                continue;
            }

            var line = rawLine.Trim();
            if (TryParseJsonEvent(line, out var streamEvent))
            {
                events.Add(streamEvent!);
                continue;
            }

            events.Add(new ContainerStreamEvent(
                Type: "text",
                Text: line,
                SessionId: null,
                OccurredAt: DateTimeOffset.UtcNow));
        }

        return events;
    }

    private static bool TryParseJsonEvent(string line, out ContainerStreamEvent? streamEvent)
    {
        streamEvent = null;

        if (!line.StartsWith("{", StringComparison.Ordinal) || !line.EndsWith("}", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<ContainerStreamEnvelope>(line, JsonOptions);
            if (envelope is null)
            {
                return false;
            }

            streamEvent = new ContainerStreamEvent(
                Type: string.IsNullOrWhiteSpace(envelope.Type) ? "text" : envelope.Type,
                Text: envelope.Text,
                SessionId: envelope.SessionId,
                OccurredAt: envelope.OccurredAt ?? DateTimeOffset.UtcNow);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed record ContainerStreamEnvelope(
        string? Type,
        string? Text,
        string? SessionId,
        DateTimeOffset? OccurredAt
    );
}
