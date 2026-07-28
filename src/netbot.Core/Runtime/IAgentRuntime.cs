namespace netbot.Core.Runtime;

public interface IAgentRuntime
{
    Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default);

    IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default);
}