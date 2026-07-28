using netbot.Core.Queue;
using netbot.Core.Observability;

namespace netbot.Infrastructure.Queue;

public sealed class GroupQueue : IGroupQueue
{
    private readonly object gate = new();
    private readonly Dictionary<string, GroupState> groups = new(StringComparer.Ordinal);
    private readonly Queue<string> waitingGroups = new();
    private readonly HashSet<string> waitingSet = new(StringComparer.Ordinal);
    private readonly GroupQueueOptions options;
    private Func<string, CancellationToken, Task<bool>>? processMessagesHandler;
    private int activeCount;
    private bool shuttingDown;

    public GroupQueue(GroupQueueOptions options)
    {
        if (options.MaxConcurrentGroups <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options.MaxConcurrentGroups), "MaxConcurrentGroups must be greater than zero.");
        }

        if (options.MaxMessageRetries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options.MaxMessageRetries), "MaxMessageRetries must be zero or greater.");
        }

        this.options = options;
    }

    public void SetProcessMessagesHandler(Func<string, CancellationToken, Task<bool>> handler)
    {
        processMessagesHandler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    public void EnqueueMessageCheck(string groupJid)
    {
        if (string.IsNullOrWhiteSpace(groupJid))
        {
            throw new ArgumentException("Group JID is required.", nameof(groupJid));
        }

        lock (gate)
        {
            if (shuttingDown)
            {
                return;
            }

            var state = GetOrCreateState(groupJid);

            if (state.Active)
            {
                state.PendingMessages = true;
                NetbotLog.Info("queue.message.defer", new Dictionary<string, object?>
                {
                    ["groupJid"] = groupJid,
                    ["reason"] = "active"
                });
                return;
            }

            if (activeCount >= options.MaxConcurrentGroups)
            {
                state.PendingMessages = true;
                EnsureWaiting(groupJid);
                NetbotLog.Info("queue.message.defer", new Dictionary<string, object?>
                {
                    ["groupJid"] = groupJid,
                    ["reason"] = "concurrency_limit"
                });
                return;
            }

            _ = RunMessagesAsync(groupJid, CancellationToken.None);
            NetbotLog.Info("queue.message.enqueue", new Dictionary<string, object?>
            {
                ["groupJid"] = groupJid
            });
        }
    }

    public void EnqueueTask(string groupJid, string taskId, Func<CancellationToken, Task> taskWork)
    {
        if (string.IsNullOrWhiteSpace(groupJid))
        {
            throw new ArgumentException("Group JID is required.", nameof(groupJid));
        }

        if (string.IsNullOrWhiteSpace(taskId))
        {
            throw new ArgumentException("Task ID is required.", nameof(taskId));
        }

        ArgumentNullException.ThrowIfNull(taskWork);

        lock (gate)
        {
            if (shuttingDown)
            {
                return;
            }

            var state = GetOrCreateState(groupJid);
            if (string.Equals(state.ActiveTaskId, taskId, StringComparison.Ordinal))
            {
                NetbotLog.Info("queue.task.skip", new Dictionary<string, object?>
                {
                    ["groupJid"] = groupJid,
                    ["taskId"] = taskId,
                    ["reason"] = "already_active"
                });
                return;
            }

            if (state.PendingTasks.Any(task => string.Equals(task.Id, taskId, StringComparison.Ordinal)))
            {
                return;
            }

            var queuedTask = new QueuedTask(taskId, taskWork);

            if (state.Active)
            {
                state.PendingTasks.Enqueue(queuedTask);
                NetbotLog.Info("queue.task.defer", new Dictionary<string, object?>
                {
                    ["groupJid"] = groupJid,
                    ["taskId"] = taskId,
                    ["reason"] = "active"
                });
                return;
            }

            if (activeCount >= options.MaxConcurrentGroups)
            {
                state.PendingTasks.Enqueue(queuedTask);
                EnsureWaiting(groupJid);
                NetbotLog.Info("queue.task.defer", new Dictionary<string, object?>
                {
                    ["groupJid"] = groupJid,
                    ["taskId"] = taskId,
                    ["reason"] = "concurrency_limit"
                });
                return;
            }

            _ = RunTaskAsync(groupJid, queuedTask, CancellationToken.None);
            NetbotLog.Info("queue.task.enqueue", new Dictionary<string, object?>
            {
                ["groupJid"] = groupJid,
                ["taskId"] = taskId
            });
        }
    }

    public Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            shuttingDown = true;
            waitingGroups.Clear();
            waitingSet.Clear();
        }

        NetbotLog.Info("queue.shutdown");

        return Task.CompletedTask;
    }

    private GroupState GetOrCreateState(string groupJid)
    {
        if (!groups.TryGetValue(groupJid, out var state))
        {
            state = new GroupState();
            groups[groupJid] = state;
        }

        return state;
    }

    private void EnsureWaiting(string groupJid)
    {
        if (waitingSet.Add(groupJid))
        {
            waitingGroups.Enqueue(groupJid);
        }
    }

    private async Task RunMessagesAsync(string groupJid, CancellationToken cancellationToken)
    {
        var handler = processMessagesHandler;
        if (handler is null)
        {
            throw new InvalidOperationException("GroupQueue message handler is not configured.");
        }

        lock (gate)
        {
            var state = GetOrCreateState(groupJid);
            state.Active = true;
            state.PendingMessages = false;
            activeCount++;
        }

        try
        {
            NetbotLog.Info("queue.message.dispatch", new Dictionary<string, object?>
            {
                ["groupJid"] = groupJid
            });

            // Debounce: wait a short window so that burst messages from the same sender
            // all land in SQLite before GetNewMessagesAsync runs. Any EnqueueMessageCheck
            // calls during this window set PendingMessages=true; we clear it here so the
            // messages are absorbed into this run rather than triggering a redundant second run.
            var debounce = options.EffectiveMessageDebounce;
            if (debounce > TimeSpan.Zero)
            {
                await Task.Delay(debounce, cancellationToken).ConfigureAwait(false);
                lock (gate)
                {
                    GetOrCreateState(groupJid).PendingMessages = false;
                }
            }

            var success = await handler(groupJid, cancellationToken);
            lock (gate)
            {
                var state = GetOrCreateState(groupJid);
                if (success)
                {
                    state.RetryCount = 0;
                }
                else
                {
                    ScheduleRetryUnsafe(groupJid, state);
                }
            }
        }
        catch (Exception ex)
        {
            NetbotLog.Error("queue.message.exception", ex, new Dictionary<string, object?>
            {
                ["groupJid"] = groupJid
            });
            lock (gate)
            {
                var state = GetOrCreateState(groupJid);
                ScheduleRetryUnsafe(groupJid, state);
            }
        }
        finally
        {
            FinishGroupRun(groupJid);
        }
    }

    private async Task RunTaskAsync(string groupJid, QueuedTask task, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var state = GetOrCreateState(groupJid);
            state.Active = true;
            state.ActiveTaskId = task.Id;
            activeCount++;
        }

        try
        {
            NetbotLog.Info("queue.task.dispatch", new Dictionary<string, object?>
            {
                ["groupJid"] = groupJid,
                ["taskId"] = task.Id
            });
            await task.Work(cancellationToken);
        }
        catch (Exception ex)
        {
            NetbotLog.Error("queue.task.exception", ex, new Dictionary<string, object?>
            {
                ["groupJid"] = groupJid,
                ["taskId"] = task.Id
            });
            throw;
        }
        finally
        {
            FinishGroupRun(groupJid);
        }
    }

    private void FinishGroupRun(string groupJid)
    {
        QueuedTask? nextTask = null;
        var runMessages = false;

        lock (gate)
        {
            var state = GetOrCreateState(groupJid);
            state.Active = false;
            state.ActiveTaskId = null;
            activeCount = Math.Max(0, activeCount - 1);

            if (!shuttingDown)
            {
                if (state.PendingTasks.Count > 0 && activeCount < options.MaxConcurrentGroups)
                {
                    nextTask = state.PendingTasks.Dequeue();
                }
                else if (state.PendingMessages && activeCount < options.MaxConcurrentGroups)
                {
                    runMessages = true;
                }
                else if (state.PendingTasks.Count > 0 || state.PendingMessages)
                {
                    EnsureWaiting(groupJid);
                }
            }
        }

        if (nextTask is not null)
        {
            _ = RunTaskAsync(groupJid, nextTask, CancellationToken.None);
            DrainWaiting();
            return;
        }

        if (runMessages)
        {
            _ = RunMessagesAsync(groupJid, CancellationToken.None);
            DrainWaiting();
            return;
        }

        DrainWaiting();
    }

    private void DrainWaiting()
    {
        while (true)
        {
            string? nextGroup = null;
            QueuedTask? nextTask = null;
            var runMessages = false;

            lock (gate)
            {
                if (shuttingDown || activeCount >= options.MaxConcurrentGroups || waitingGroups.Count == 0)
                {
                    return;
                }

                nextGroup = waitingGroups.Dequeue();
                waitingSet.Remove(nextGroup);

                var state = GetOrCreateState(nextGroup);
                if (state.Active)
                {
                    continue;
                }

                if (state.PendingTasks.Count > 0)
                {
                    nextTask = state.PendingTasks.Dequeue();
                }
                else if (state.PendingMessages)
                {
                    runMessages = true;
                }
            }

            if (nextTask is not null)
            {
                _ = RunTaskAsync(nextGroup, nextTask, CancellationToken.None);
                continue;
            }

            if (runMessages)
            {
                _ = RunMessagesAsync(nextGroup, CancellationToken.None);
                continue;
            }
        }
    }

    private void ScheduleRetryUnsafe(string groupJid, GroupState state)
    {
        state.RetryCount++;
        if (state.RetryCount > options.MaxMessageRetries)
        {
            state.RetryCount = 0;
            NetbotLog.Info("queue.message.retry_exhausted", new Dictionary<string, object?>
            {
                ["groupJid"] = groupJid
            });
            return;
        }

        var factor = Math.Pow(2, state.RetryCount - 1);
        var delay = TimeSpan.FromMilliseconds(options.EffectiveBaseRetryDelay.TotalMilliseconds * factor);

        _ = Task.Run(async () =>
        {
            await Task.Delay(delay).ConfigureAwait(false);
            NetbotLog.Info("queue.message.retry", new Dictionary<string, object?>
            {
                ["groupJid"] = groupJid,
                ["retryCount"] = state.RetryCount,
                ["delayMs"] = delay.TotalMilliseconds
            });
            EnqueueMessageCheck(groupJid);
        });
    }

    private sealed class GroupState
    {
        public bool Active { get; set; }
        public string? ActiveTaskId { get; set; }
        public bool PendingMessages { get; set; }
        public int RetryCount { get; set; }
        public Queue<QueuedTask> PendingTasks { get; } = new();
    }

    private sealed record QueuedTask(string Id, Func<CancellationToken, Task> Work);
}
