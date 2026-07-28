using netbot.Core.Queue;
using netbot.Infrastructure.Queue;

namespace netbot.Infrastructure.Tests;

public sealed class GroupQueueTests
{
    [Fact]
    public async Task EnqueueTask_SerializesWorkPerGroup()
    {
        var queue = new GroupQueue(new GroupQueueOptions(MaxConcurrentGroups: 2, MaxMessageRetries: 2, BaseRetryDelay: TimeSpan.FromMilliseconds(10)));
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedOrder = new List<string>();

        queue.EnqueueTask("group-a", "task-1", async _ =>
        {
            observedOrder.Add("task-1:start");
            firstStarted.TrySetResult();
            await releaseFirst.Task;
            observedOrder.Add("task-1:end");
        });

        await WaitAsync(firstStarted.Task, TimeSpan.FromSeconds(2));

        queue.EnqueueTask("group-a", "task-2", _ =>
        {
            observedOrder.Add("task-2:start");
            secondStarted.TrySetResult();
            return Task.CompletedTask;
        });

        await Task.Delay(75);
        Assert.False(secondStarted.Task.IsCompleted);

        releaseFirst.TrySetResult();
        await WaitAsync(secondStarted.Task, TimeSpan.FromSeconds(2));

        Assert.Equal(new[] { "task-1:start", "task-1:end", "task-2:start" }, observedOrder);
    }

    [Fact]
    public async Task EnqueueTask_DoesNotQueueDuplicateTaskWhileActive()
    {
        var queue = new GroupQueue(new GroupQueueOptions(MaxConcurrentGroups: 1, MaxMessageRetries: 1, BaseRetryDelay: TimeSpan.FromMilliseconds(10)));
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runCount = 0;

        queue.EnqueueTask("group-a", "task-1", async _ =>
        {
            Interlocked.Increment(ref runCount);
            firstStarted.TrySetResult();
            await releaseFirst.Task;
        });

        await WaitAsync(firstStarted.Task, TimeSpan.FromSeconds(2));

        queue.EnqueueTask("group-a", "task-1", _ =>
        {
            Interlocked.Increment(ref runCount);
            return Task.CompletedTask;
        });

        releaseFirst.TrySetResult();
        await Task.Delay(150);

        Assert.Equal(1, runCount);
    }

    [Fact]
    public async Task Drain_PrioritizesQueuedTasksBeforePendingMessages()
    {
        var queue = new GroupQueue(new GroupQueueOptions(MaxConcurrentGroups: 1, MaxMessageRetries: 1, BaseRetryDelay: TimeSpan.FromMilliseconds(10)));
        var releaseTask = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var messageProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var taskProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();

        queue.SetProcessMessagesHandler((group, _) =>
        {
            events.Add($"message:{group}");
            messageProcessed.TrySetResult();
            return Task.FromResult(true);
        });

        queue.EnqueueTask("group-a", "long", async _ =>
        {
            events.Add("long:start");
            await releaseTask.Task;
            events.Add("long:end");
        });

        await Task.Delay(50);
        queue.EnqueueMessageCheck("group-a");
        queue.EnqueueTask("group-a", "queued", _ =>
        {
            events.Add("queued:task");
            taskProcessed.TrySetResult();
            return Task.CompletedTask;
        });

        releaseTask.TrySetResult();

        await WaitAsync(taskProcessed.Task, TimeSpan.FromSeconds(2));
        await WaitAsync(messageProcessed.Task, TimeSpan.FromSeconds(2));

        var taskIndex = events.FindIndex(static value => value == "queued:task");
        var messageIndex = events.FindIndex(static value => value.StartsWith("message:", StringComparison.Ordinal));

        Assert.True(taskIndex >= 0);
        Assert.True(messageIndex >= 0);
        Assert.True(taskIndex < messageIndex);
    }

    [Fact]
    public async Task MessageProcessing_FailureRetriesWithBackoff()
    {
        var queue = new GroupQueue(new GroupQueueOptions(MaxConcurrentGroups: 1, MaxMessageRetries: 3, BaseRetryDelay: TimeSpan.FromMilliseconds(20)));
        var attempts = 0;
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        queue.SetProcessMessagesHandler((_, _) =>
        {
            attempts++;
            if (attempts < 2)
            {
                return Task.FromResult(false);
            }

            retried.TrySetResult();
            return Task.FromResult(true);
        });

        queue.EnqueueMessageCheck("group-a");
        await WaitAsync(retried.Task, TimeSpan.FromSeconds(3));

        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Shutdown_IgnoresNewWork()
    {
        var queue = new GroupQueue(new GroupQueueOptions(MaxConcurrentGroups: 1, MaxMessageRetries: 1, BaseRetryDelay: TimeSpan.FromMilliseconds(10)));
        var ran = false;

        await queue.ShutdownAsync();

        queue.EnqueueTask("group-a", "task-1", _ =>
        {
            ran = true;
            return Task.CompletedTask;
        });

        queue.SetProcessMessagesHandler((_, _) =>
        {
            ran = true;
            return Task.FromResult(true);
        });

        queue.EnqueueMessageCheck("group-a");

        await Task.Delay(100);
        Assert.False(ran);
    }

    [Fact]
    public async Task MessageDebounce_AbsorbsBurstChecksIntoOneHandlerCall()
    {
        // Two rapid EnqueueMessageCheck calls during the debounce window must result
        // in exactly one handler invocation, not two.
        var debounce = TimeSpan.FromMilliseconds(80);
        var queue = new GroupQueue(new GroupQueueOptions(
            MaxConcurrentGroups: 2,
            MaxMessageRetries: 1,
            BaseRetryDelay: TimeSpan.FromMilliseconds(10),
            MessageDebounce: debounce));

        var invocations = 0;
        var handlerComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        queue.SetProcessMessagesHandler((_, _) =>
        {
            Interlocked.Increment(ref invocations);
            handlerComplete.TrySetResult();
            return Task.FromResult(true);
        });

        // First check — starts the debounce window.
        queue.EnqueueMessageCheck("group-a");

        // Second check arrives during the debounce delay.
        await Task.Delay(20);
        queue.EnqueueMessageCheck("group-a");

        // Wait comfortably beyond the debounce window for the handler to finish.
        await WaitAsync(handlerComplete.Task, TimeSpan.FromSeconds(3));

        // Give a short extra window to catch any spurious second invocation.
        await Task.Delay(debounce + TimeSpan.FromMilliseconds(50));

        Assert.Equal(1, invocations);
    }

    [Fact]
    public async Task MessageDebounce_Disabled_WhenSetToZero()
    {
        // MessageDebounce = TimeSpan.Zero must disable the debounce delay entirely.
        var queue = new GroupQueue(new GroupQueueOptions(
            MaxConcurrentGroups: 2,
            MaxMessageRetries: 1,
            BaseRetryDelay: TimeSpan.FromMilliseconds(10),
            MessageDebounce: TimeSpan.Zero));

        var invocations = 0;
        var handlerComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        queue.SetProcessMessagesHandler((_, _) =>
        {
            if (Interlocked.Increment(ref invocations) == 1)
            {
                handlerComplete.TrySetResult();
            }
            return Task.FromResult(true);
        });

        queue.EnqueueMessageCheck("group-a");

        // Handler should fire almost immediately (no debounce delay).
        await WaitAsync(handlerComplete.Task, TimeSpan.FromSeconds(2));

        Assert.True(invocations >= 1);
    }

    private static async Task WaitAsync(Task task, TimeSpan timeout)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeout));
        Assert.Same(task, completed);
        await task;
    }
}
