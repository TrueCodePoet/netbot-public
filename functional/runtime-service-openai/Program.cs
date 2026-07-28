using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;

var builder = WebApplication.CreateBuilder(args);

var app = builder.Build();

var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
var model = Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-4.1-mini";
var baseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? "https://api.openai.com/v1";
var port = Environment.GetEnvironmentVariable("PORT") ?? "5057";
var temperatureRaw = Environment.GetEnvironmentVariable("OPENAI_TEMPERATURE");
var sessionStorePath = Environment.GetEnvironmentVariable("SESSION_STORE_PATH")
    ?? Path.Combine(Directory.GetCurrentDirectory(), "data", "sessions.json");

if (string.IsNullOrWhiteSpace(apiKey))
{
    Console.Error.WriteLine("OPENAI_API_KEY is required.");
    return;
}

float? temperature = null;
if (!string.IsNullOrWhiteSpace(temperatureRaw))
{
    if (!float.TryParse(temperatureRaw, out var parsedTemperature))
    {
        Console.Error.WriteLine("OPENAI_TEMPERATURE must be a valid number when set.");
        return;
    }

    temperature = parsedTemperature;
}

var sessionStore = new JsonSessionStore(sessionStorePath);
var sessions = await sessionStore.LoadAsync();
var sessionLock = new SemaphoreSlim(1, 1);
var httpClient = new HttpClient
{
    BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/")
};
httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

app.MapGet("/health", () => Results.Ok(new
{
    ok = true,
    model,
    baseUrl,
    sessionStorePath,
    sessionCount = sessions.Count,
    timestamp = DateTimeOffset.UtcNow
}));

app.MapPost("/run", async (RuntimeRunRequest request, CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.GroupFolder)
        || string.IsNullOrWhiteSpace(request.ChatJid)
        || string.IsNullOrWhiteSpace(request.Prompt))
    {
        return Results.BadRequest(new RuntimeRunResponse(
            Succeeded: false,
            Result: null,
            NewSessionId: request.SessionId,
            Error: "groupFolder, chatJid, and prompt are required."));
    }

    var sessionId = string.IsNullOrWhiteSpace(request.SessionId)
        ? $"sess-{Guid.NewGuid():N}"
        : request.SessionId!;

    OpenAiMessage[] messagesForCompletion;
    await sessionLock.WaitAsync(cancellationToken);
    try
    {
        var history = sessions.GetOrAdd(sessionId, _ =>
        [
            new OpenAiMessage("system", "You are a concise, reliable assistant for netbot runtime validation.")
        ]);

        history.Add(new OpenAiMessage("user", request.Prompt));
        messagesForCompletion = history.ToArray();
    }
    finally
    {
        sessionLock.Release();
    }

    var payload = new Dictionary<string, object?>
    {
        ["model"] = model,
        ["messages"] = messagesForCompletion.Select(message => new { role = message.Role, content = message.Content }).ToArray()
    };

    if (temperature.HasValue)
    {
        payload["temperature"] = temperature.Value;
    }

    try
    {
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await httpClient.PostAsync("chat/completions", content, cancellationToken);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            return Results.Json(new RuntimeRunResponse(
                Succeeded: false,
                Result: null,
                NewSessionId: sessionId,
                Error: $"OpenAI request failed ({(int)response.StatusCode}): {raw}"));
        }

        using var doc = JsonDocument.Parse(raw);
        var assistantText = doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString()?
            .Trim();

        if (string.IsNullOrWhiteSpace(assistantText))
        {
            return Results.Json(new RuntimeRunResponse(
                Succeeded: false,
                Result: null,
                NewSessionId: sessionId,
                Error: "OpenAI returned empty content."));
        }

        await sessionLock.WaitAsync(cancellationToken);
        try
        {
            var history = sessions.GetOrAdd(sessionId, _ =>
            [
                new OpenAiMessage("system", "You are a concise, reliable assistant for netbot runtime validation.")
            ]);

            history.Add(new OpenAiMessage("assistant", assistantText));
            await sessionStore.SaveAsync(sessions, cancellationToken);
        }
        finally
        {
            sessionLock.Release();
        }

        return Results.Json(new RuntimeRunResponse(
            Succeeded: true,
            Result: assistantText,
            NewSessionId: sessionId,
            Error: null));
    }
    catch (Exception ex)
    {
        return Results.Json(new RuntimeRunResponse(
            Succeeded: false,
            Result: null,
            NewSessionId: sessionId,
            Error: ex.Message));
    }
});

app.MapPost("/stream", () => Results.StatusCode(StatusCodes.Status501NotImplemented));

app.MapMethods("/{**path}", ["GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS", "HEAD"],
    (HttpContext context) => ProxyUpstreamAsync(context, httpClient));

app.Urls.Clear();
app.Urls.Add($"http://127.0.0.1:{port}");

Console.WriteLine($"runtime-service-openai listening on http://127.0.0.1:{port}");
Console.WriteLine($"model={model}");
Console.WriteLine($"sessionStorePath={sessionStorePath}");
Console.WriteLine($"loadedSessions={sessions.Count}");

await app.RunAsync();

static async Task ProxyUpstreamAsync(HttpContext context, HttpClient httpClient)
{
    var upstreamPath = NormalizeProxyPath(context.Request.Path.Value);
    if (string.IsNullOrWhiteSpace(upstreamPath))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    using var requestMessage = new HttpRequestMessage(new HttpMethod(context.Request.Method), AppendQuery(upstreamPath, context.Request.QueryString.Value));
    CopyRequestHeaders(context.Request, requestMessage);

    if (context.Request.ContentLength > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
    {
        requestMessage.Content = new StreamContent(context.Request.Body);
        CopyContentHeaders(context.Request, requestMessage.Content.Headers);
    }

    using var upstreamResponse = await httpClient.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
    context.Response.StatusCode = (int)upstreamResponse.StatusCode;

    foreach (var header in upstreamResponse.Headers)
    {
        context.Response.Headers[header.Key] = header.Value.ToArray();
    }

    foreach (var header in upstreamResponse.Content.Headers)
    {
        context.Response.Headers[header.Key] = header.Value.ToArray();
    }

    context.Response.Headers.Remove("transfer-encoding");
    await upstreamResponse.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
}

static string NormalizeProxyPath(string? path)
{
    var normalized = (path ?? string.Empty).Trim();
    if (string.IsNullOrWhiteSpace(normalized) || normalized == "/")
    {
        return string.Empty;
    }

    normalized = normalized.TrimStart('/');
    if (normalized.StartsWith("v1/", StringComparison.OrdinalIgnoreCase))
    {
        normalized = normalized[3..];
    }

    return normalized;
}

static string AppendQuery(string path, string? queryString)
{
    return string.IsNullOrWhiteSpace(queryString) ? path : $"{path}{queryString}";
}

static void CopyRequestHeaders(HttpRequest request, HttpRequestMessage requestMessage)
{
    foreach (var header in request.Headers)
    {
        if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
            || header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
            || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
        {
            continue;
        }

        requestMessage.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
    }
}

static void CopyContentHeaders(HttpRequest request, System.Net.Http.Headers.HttpContentHeaders headers)
{
    foreach (var header in request.Headers)
    {
        if (header.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)
            && !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
        {
            headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
        }
    }
}

file sealed record RuntimeRunRequest(
    string GroupFolder,
    string ChatJid,
    string Prompt,
    string? SessionId,
    bool IsScheduledTask,
    string? CorrelationId);

file sealed record RuntimeRunResponse(
    bool Succeeded,
    string? Result,
    string? NewSessionId,
    string? Error);

file sealed record OpenAiMessage(string Role, string Content);

file sealed class JsonSessionStore
{
    private readonly string filePath;
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    public JsonSessionStore(string filePath)
    {
        this.filePath = filePath;
    }

    public async Task<ConcurrentDictionary<string, List<OpenAiMessage>>> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
        {
            return new ConcurrentDictionary<string, List<OpenAiMessage>>(StringComparer.Ordinal);
        }

        try
        {
            var json = await File.ReadAllTextAsync(filePath, cancellationToken);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new ConcurrentDictionary<string, List<OpenAiMessage>>(StringComparer.Ordinal);
            }

            var loaded = JsonSerializer.Deserialize<Dictionary<string, List<OpenAiMessage>>>(json, SerializerOptions)
                ?? new Dictionary<string, List<OpenAiMessage>>(StringComparer.Ordinal);

            return new ConcurrentDictionary<string, List<OpenAiMessage>>(
                loaded.Select(kvp => new KeyValuePair<string, List<OpenAiMessage>>(kvp.Key, kvp.Value ?? [])),
                StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to load session store '{filePath}': {ex.Message}");
            return new ConcurrentDictionary<string, List<OpenAiMessage>>(StringComparer.Ordinal);
        }
    }

    public async Task SaveAsync(ConcurrentDictionary<string, List<OpenAiMessage>> sessions, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var snapshot = sessions.ToDictionary(
            kvp => kvp.Key,
            kvp => kvp.Value.ToList(),
            StringComparer.Ordinal);

        var json = JsonSerializer.Serialize(snapshot, SerializerOptions);
        var tempPath = filePath + ".tmp";
        await File.WriteAllTextAsync(tempPath, json, cancellationToken);
        File.Move(tempPath, filePath, overwrite: true);
    }
}
