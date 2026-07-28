using netbot.Core.Runtime;

namespace netbot.Infrastructure.Runtime;

public sealed record RuntimeTurnExecutionResult(
    bool Succeeded,
    string? Result,
    string? NewSessionId,
    string? Error,
    IReadOnlyList<AgentStreamEvent> Events);

public static class RuntimeTurnExecutor
{
    public static async Task<RuntimeTurnExecutionResult> ExecuteAsync(
        IAgentRuntime runtime,
        AgentRunRequest request,
        Func<AgentStreamEvent, ValueTask>? onEvent = null,
        CancellationToken cancellationToken = default)
    {
        var events = new List<AgentStreamEvent>();
        var accumulated = new System.Text.StringBuilder();
        var sawTextDelta = false;
        var anyEvents = false;
        var succeeded = true;
        string? error = null;
        string? newSessionId = null;

        await foreach (var rawEvent in runtime.StreamTurnAsync(request, cancellationToken).ConfigureAwait(false))
        {
            anyEvents = true;
            var normalizedEvent = Normalize(rawEvent);
            events.Add(normalizedEvent);
            if (onEvent is not null)
            {
                await onEvent(normalizedEvent).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(normalizedEvent.NewSessionId))
            {
                newSessionId = normalizedEvent.NewSessionId;
            }

            if (string.Equals(normalizedEvent.EventType, AgentStreamEventTypes.Error, StringComparison.Ordinal))
            {
                succeeded = false;
                error = normalizedEvent.Text;
                continue;
            }

            if (string.IsNullOrEmpty(normalizedEvent.Text))
            {
                continue;
            }

            if (string.Equals(normalizedEvent.EventType, AgentStreamEventTypes.Text, StringComparison.Ordinal))
            {
                sawTextDelta = true;
                accumulated.Append(normalizedEvent.Text);
                continue;
            }

            if (string.Equals(normalizedEvent.EventType, AgentStreamEventTypes.Result, StringComparison.Ordinal) && !sawTextDelta)
            {
                accumulated.Append(normalizedEvent.Text);
            }
        }

        if (!anyEvents)
        {
            var fallback = await runtime.RunTurnAsync(request, cancellationToken).ConfigureAwait(false);
            var fallbackEvent = new AgentStreamEvent(
                fallback.Succeeded ? AgentStreamEventTypes.Result : AgentStreamEventTypes.Error,
                fallback.Succeeded ? fallback.Result : fallback.Error,
                fallback.NewSessionId,
                DateTimeOffset.UtcNow);

            events.Add(fallbackEvent);
            if (onEvent is not null)
            {
                await onEvent(fallbackEvent).ConfigureAwait(false);
            }

            return new RuntimeTurnExecutionResult(
                fallback.Succeeded,
                fallback.Result,
                fallback.NewSessionId,
                fallback.Error,
                events);
        }

        return new RuntimeTurnExecutionResult(
            succeeded,
            accumulated.Length == 0 ? null : accumulated.ToString(),
            newSessionId,
            error,
            events);
    }

    private static AgentStreamEvent Normalize(AgentStreamEvent streamEvent)
    {
        var normalizedType = NormalizeType(streamEvent.EventType);
        return streamEvent with { EventType = normalizedType };
    }

    private static string NormalizeType(string? eventType)
    {
        var normalized = (eventType ?? string.Empty).Trim().ToLowerInvariant().Replace('-', '_');
        return normalized switch
        {
            "text" or "message" or "delta" or "text_delta" or "message_delta" => AgentStreamEventTypes.Text,
            "reasoning" or "thinking" => AgentStreamEventTypes.Reasoning,
            "tool" or "tool_start" or "tool_execution_start" => AgentStreamEventTypes.Tool,
            "result" or "final" => AgentStreamEventTypes.Result,
            "error" => AgentStreamEventTypes.Error,
            "message_start" => AgentStreamEventTypes.MessageStart,
            "message_end" => AgentStreamEventTypes.MessageEnd,
            "status" => AgentStreamEventTypes.Status,
            _ => string.IsNullOrWhiteSpace(normalized) ? AgentStreamEventTypes.Status : normalized,
        };
    }
}