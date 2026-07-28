using System.Net.Http.Json;
using netbot.Core.Runtime;

namespace netbot.App;

public sealed class OpenAiCompatibleHostRuntime(string rootPath) : IAgentRuntime
{
    private readonly string rootPath = rootPath;

    public async Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = new HttpClient
            {
                BaseAddress = ResolveServiceBaseUri(),
            };

            using var response = await client.PostAsJsonAsync("run", new RuntimeServiceRunRequest(
                GroupFolder: request.GroupFolder,
                ChatJid: request.ChatJid,
                Prompt: request.Prompt,
                SessionId: request.SessionId,
                IsScheduledTask: request.IsScheduledTask,
                CorrelationId: request.CorrelationId), cancellationToken);

            var payload = await response.Content.ReadFromJsonAsync<RuntimeServiceRunResponse>(cancellationToken: cancellationToken);
            if (payload is not null)
            {
                return new AgentRunResult(payload.Succeeded, payload.Result, payload.NewSessionId, payload.Error);
            }

            var raw = await response.Content.ReadAsStringAsync(cancellationToken);
            return new AgentRunResult(
                Succeeded: false,
                Result: null,
                NewSessionId: request.SessionId,
                Error: string.IsNullOrWhiteSpace(raw)
                    ? $"Host runtime service returned HTTP {(int)response.StatusCode} with no body."
                    : $"Host runtime service returned HTTP {(int)response.StatusCode}: {raw}");
        }
        catch (Exception ex)
        {
            return new AgentRunResult(false, null, request.SessionId, ex.Message);
        }
    }

    public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(
        AgentRunRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var result = await RunTurnAsync(request, cancellationToken);
        yield return new AgentStreamEvent(
            EventType: result.Succeeded ? AgentStreamEventTypes.Result : AgentStreamEventTypes.Error,
            Text: result.Succeeded ? result.Result : result.Error,
            NewSessionId: result.NewSessionId,
            OccurredAt: DateTimeOffset.UtcNow);
    }

    private Uri ResolveServiceBaseUri()
    {
        var configuredBaseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
        if (string.IsNullOrWhiteSpace(configuredBaseUrl))
        {
            throw new InvalidOperationException("Host runtime requires OPENAI_BASE_URL to point at the local netbot-compatible runtime service.");
        }

        if (!Uri.TryCreate(configuredBaseUrl, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException($"OPENAI_BASE_URL is not a valid absolute URL: {configuredBaseUrl}");
        }

        var builder = new UriBuilder(uri)
        {
            Path = NormalizeServicePath(uri.AbsolutePath),
            Query = string.Empty,
        };

        return builder.Uri;
    }

    private static string NormalizeServicePath(string path)
    {
        var trimmed = (path ?? string.Empty).TrimEnd('/');
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^3];
        }

        return string.IsNullOrWhiteSpace(trimmed) ? "/" : $"{trimmed}/";
    }
}

file sealed record RuntimeServiceRunRequest(
    string GroupFolder,
    string ChatJid,
    string Prompt,
    string? SessionId,
    bool IsScheduledTask,
    string? CorrelationId);

file sealed record RuntimeServiceRunResponse(
    bool Succeeded,
    string? Result,
    string? NewSessionId,
    string? Error);