using netbot.Core.Hosting;
using netbot.Core.Runtime;

namespace netbot.Infrastructure.Hosting;

public sealed class AgenticEngine : IAgenticEngine
{
    private readonly IAgentRuntime runtime;

    public AgenticEngine(IAgentRuntime runtime)
    {
        this.runtime = runtime;
    }

    public async Task<AgentEngineResponse> RunTurnAsync(AgentEngineRequest request, CancellationToken cancellationToken = default)
    {
        var runtimeResult = await runtime.RunTurnAsync(
            new AgentRunRequest(
                request.GroupFolder,
                request.ChatJid,
                request.Prompt,
                request.SessionId,
                request.IsScheduledTask,
                request.CorrelationId),
            cancellationToken);

        return new AgentEngineResponse(
            runtimeResult.Succeeded,
            runtimeResult.Result,
            runtimeResult.NewSessionId,
            runtimeResult.Error);
    }

    public IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentEngineRequest request, CancellationToken cancellationToken = default)
    {
        return runtime.StreamTurnAsync(
            new AgentRunRequest(
                request.GroupFolder,
                request.ChatJid,
                request.Prompt,
                request.SessionId,
                request.IsScheduledTask,
                request.CorrelationId),
            cancellationToken);
    }
}
