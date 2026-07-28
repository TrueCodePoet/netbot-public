namespace netbot.Core.Errors;

public static class DeterministicErrorClassifier
{
    public static NetbotErrorCode Classify(Exception exception)
    {
        return exception switch
        {
            NetbotException netbotException => netbotException.Code,
            TimeoutException => NetbotErrorCode.Timeout,
            OperationCanceledException => NetbotErrorCode.Timeout,
            UnauthorizedAccessException => NetbotErrorCode.Unauthorized,
            ArgumentException => NetbotErrorCode.InvalidRequest,
            InvalidOperationException => NetbotErrorCode.RuntimeUnavailable,
            HttpRequestException => NetbotErrorCode.DependencyFailure,
            _ => NetbotErrorCode.Unknown
        };
    }
}
