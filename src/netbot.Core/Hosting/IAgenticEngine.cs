using netbot.Core.Runtime;

namespace netbot.Core.Hosting;

public interface IAgenticEngine
{
    Task<AgentEngineResponse> RunTurnAsync(AgentEngineRequest request, CancellationToken cancellationToken = default);

    IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentEngineRequest request, CancellationToken cancellationToken = default);
}
