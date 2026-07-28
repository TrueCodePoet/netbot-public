using netbot.Core.Runtime;
using netbot.Infrastructure.Runtime;

namespace netbot.Infrastructure.Tests;

public sealed class RuntimeTurnExecutorTests
{
	[Fact]
	public async Task ExecuteAsync_NormalizesLegacyMessageEventsIntoText()
	{
		var runtime = new StubRuntime(
			[
				new AgentStreamEvent("message", "hello ", null, DateTimeOffset.UtcNow),
				new AgentStreamEvent("message", "world", "sess-1", DateTimeOffset.UtcNow),
				new AgentStreamEvent("result", "ignored-final", "sess-1", DateTimeOffset.UtcNow),
			],
			new AgentRunResult(true, "ignored-final", "sess-1", null));

		var result = await RuntimeTurnExecutor.ExecuteAsync(runtime, new AgentRunRequest("main", "main@g.us", "ping", null));

		Assert.True(result.Succeeded);
		Assert.Equal("hello world", result.Result);
		Assert.Equal("sess-1", result.NewSessionId);
		Assert.Collection(
			result.Events,
			eventItem => Assert.Equal(AgentStreamEventTypes.Text, eventItem.EventType),
			eventItem => Assert.Equal(AgentStreamEventTypes.Text, eventItem.EventType),
			eventItem => Assert.Equal(AgentStreamEventTypes.Result, eventItem.EventType));
	}

	[Fact]
	public async Task ExecuteAsync_FallsBackToRunTurnWhenStreamProducesNoEvents()
	{
		var runtime = new StubRuntime([], new AgentRunResult(true, "fallback-result", "sess-2", null));

		var result = await RuntimeTurnExecutor.ExecuteAsync(runtime, new AgentRunRequest("main", "main@g.us", "ping", null));

		Assert.True(result.Succeeded);
		Assert.Equal("fallback-result", result.Result);
		Assert.Equal("sess-2", result.NewSessionId);
		Assert.Single(result.Events);
		Assert.Equal(AgentStreamEventTypes.Result, result.Events[0].EventType);
	}

	private sealed class StubRuntime(IReadOnlyList<AgentStreamEvent> streamEvents, AgentRunResult runResult) : IAgentRuntime
	{
		public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
		{
			return Task.FromResult(runResult);
		}

		public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			foreach (var streamEvent in streamEvents)
			{
				cancellationToken.ThrowIfCancellationRequested();
				yield return streamEvent;
				await Task.Yield();
			}
		}
	}
}