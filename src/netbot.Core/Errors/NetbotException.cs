namespace netbot.Core.Errors;

public sealed class NetbotException : Exception
{
    public NetbotException(NetbotErrorCode code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public NetbotErrorCode Code { get; }
}
