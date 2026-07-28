using System.Net.Http.Json;
using System.Net;

namespace netbot.Web.Services;

internal sealed class ControlApiTokenProvider(IConfiguration configuration, IHttpClientFactory httpClientFactory)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private string? accessToken;
    private DateTimeOffset expiresAt;
    private string? bootstrapTokenOverride;

    public string ApiBaseUrl { get; } = configuration["NETBOT_CONTROL_API_BASE_URL"] ?? "http://127.0.0.1:5078/";

    public bool HasBootstrapToken => !string.IsNullOrWhiteSpace(bootstrapTokenOverride) || !string.IsNullOrWhiteSpace(configuration["NETBOT_WEB_BOOTSTRAP_TOKEN"] ?? configuration["NETBOT_CONTROL_BOOTSTRAP_TOKEN"]);

    public void SetBootstrapToken(string bootstrapToken)
    {
        bootstrapTokenOverride = bootstrapToken.Trim();
        accessToken = null;
        expiresAt = default;
    }

    public void ClearBootstrapToken()
    {
        bootstrapTokenOverride = null;
        accessToken = null;
        expiresAt = default;
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(accessToken) && expiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
        {
            return accessToken;
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(accessToken) && expiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
            {
                return accessToken;
            }

            var bootstrapTokens = GetBootstrapTokens();
            if (bootstrapTokens.Count == 0)
            {
                throw new InvalidOperationException("NETBOT_WEB_BOOTSTRAP_TOKEN or NETBOT_CONTROL_BOOTSTRAP_TOKEN is required for netbot.Web.");
            }

            var client = httpClientFactory.CreateClient();
            client.BaseAddress = new Uri(ApiBaseUrl);

            TokenExchangeResponse? payload = null;
            Exception? lastError = null;

            foreach (var bootstrapToken in bootstrapTokens)
            {
                try
                {
                    payload = await ExchangeTokenAsync(client, bootstrapToken, cancellationToken);
                    break;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && string.IsNullOrWhiteSpace(bootstrapTokenOverride))
                {
                    lastError = ex;
                }
            }

            if (payload is null)
            {
                throw lastError ?? new InvalidOperationException("Control API token exchange returned an empty response.");
            }

            accessToken = payload.AccessToken;
            expiresAt = payload.ExpiresAt;
            return accessToken;
        }
        finally
        {
            gate.Release();
        }
    }

    private List<string> GetBootstrapTokens()
    {
        if (!string.IsNullOrWhiteSpace(bootstrapTokenOverride))
        {
            return [bootstrapTokenOverride.Trim()];
        }

        var candidates = new[]
        {
            configuration["NETBOT_WEB_BOOTSTRAP_TOKEN"],
            configuration["NETBOT_CONTROL_BOOTSTRAP_TOKEN"]
        };

        return candidates
            .Where(static token => !string.IsNullOrWhiteSpace(token))
            .Select(static token => token!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static async Task<TokenExchangeResponse> ExchangeTokenAsync(HttpClient client, string bootstrapToken, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync("api/auth/token", new TokenExchangeRequest(bootstrapToken), cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TokenExchangeResponse>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("Control API token exchange returned an empty response.");
    }
}

internal sealed record TokenExchangeRequest(string BootstrapToken);

internal sealed record TokenExchangeResponse(string AccessToken, DateTimeOffset ExpiresAt, string TokenType);