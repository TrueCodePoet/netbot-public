namespace netbot.Core.Runtime;

public static class AgentStreamEventTypes
{
    public const string Text = "text";
    public const string Reasoning = "reasoning";
    public const string Tool = "tool";
    public const string Result = "result";
    public const string Error = "error";
    public const string MessageStart = "message_start";
    public const string MessageEnd = "message_end";
    public const string Status = "status";
}