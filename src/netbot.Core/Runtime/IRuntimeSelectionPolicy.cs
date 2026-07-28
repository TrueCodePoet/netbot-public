namespace netbot.Core.Runtime;

public interface IRuntimeSelectionPolicy
{
    RuntimeSelectionDecision Select(AgentRunRequest request, RuntimeSelectionContext context);
}