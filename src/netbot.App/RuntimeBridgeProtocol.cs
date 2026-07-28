using System.Text.Json;
using netbot.Core.Runtime;

namespace netbot.App;

internal static class RuntimeBridgeProtocol
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static bool TryParseStreamEvent(string line, out AgentStreamEvent? streamEvent)
    {
        streamEvent = null;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<BridgeEnvelope>(line, JsonOptions);
            if (envelope?.Kind != "event")
            {
                return false;
            }

            streamEvent = new AgentStreamEvent(
                envelope.EventType ?? "result",
                envelope.Text,
                envelope.SessionId,
                envelope.OccurredAt ?? DateTimeOffset.UtcNow);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static AgentRunResult? TryParseFinalResult(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        AgentRunResult? parsed = null;
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var envelope = JsonSerializer.Deserialize<BridgeEnvelope>(line, JsonOptions);
                if (envelope?.Kind == "result")
                {
                    parsed = new AgentRunResult(
                        envelope.Succeeded ?? false,
                        envelope.Result,
                        envelope.NewSessionId,
                        envelope.Error);
                }
            }
            catch (JsonException)
            {
            }
        }

        return parsed;
    }

    private sealed record BridgeEnvelope(
        string? Kind,
        string? EventType,
        string? Text,
        string? SessionId,
        DateTimeOffset? OccurredAt,
        bool? Succeeded,
        string? Result,
        string? NewSessionId,
        string? Error);
}