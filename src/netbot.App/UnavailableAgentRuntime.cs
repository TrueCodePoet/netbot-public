using netbot.Core.Errors;
using netbot.Core.Runtime;

namespace netbot.App;

internal sealed class UnavailableAgentRuntime : IAgentRuntime
{
    private const string Message = "Bot-container runtime is required. Configure NETBOT_BOT_CONTAINER_IMAGE and runtime credentials.";

    public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
    {
        throw new NetbotException(NetbotErrorCode.RuntimeUnavailable, Message);
    }

    public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(
        AgentRunRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        throw new NetbotException(NetbotErrorCode.RuntimeUnavailable, Message);
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }
}