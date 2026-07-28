using System.Text.Json;

namespace netbot.Core.Observability;

public static class NetbotLog
{
    public static void Info(string eventName, IReadOnlyDictionary<string, object?>? fields = null)
    {
        Write("info", eventName, fields, null);
    }

    public static void Error(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null)
    {
        Write("error", eventName, fields, exception);
    }

    private static void Write(string level, string eventName, IReadOnlyDictionary<string, object?>? fields, Exception? exception)
    {
        var payload = new Dictionary<string, object?>
        {
            ["timestamp"] = DateTimeOffset.UtcNow,
            ["level"] = level,
            ["event"] = eventName
        };

        if (fields is not null)
        {
            foreach (var (key, value) in fields)
            {
                payload[key] = value;
            }
        }

        if (exception is not null)
        {
            payload["error"] = exception.Message;
            payload["errorType"] = exception.GetType().FullName;
        }

        Console.Error.WriteLine(JsonSerializer.Serialize(payload));
    }
}