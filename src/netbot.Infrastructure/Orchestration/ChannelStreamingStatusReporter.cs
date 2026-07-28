using System.Diagnostics;
using netbot.Core.Channels;
using netbot.Core.Observability;
using netbot.Core.Runtime;

namespace netbot.Infrastructure.Orchestration;

internal enum StreamStatusPhase
{
    None = 0,
    Thinking = 1,
    Tooling = 2,
    Drafting = 3
}

internal sealed class ChannelStreamingStatusReporter
{
    private readonly IChannel channel;
    private readonly string chatJid;
    private readonly StreamingStatusOptions options;
    private readonly Func<StreamStatusPhase, string> formatter;
    private readonly string liveId = $"progress-{Guid.NewGuid():N}";
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private StreamStatusPhase pendingPhase;
    private StreamStatusPhase sentPhase;
    private DateTimeOffset? lastSentAt;
    private int sentCount;
    private bool completed;

    public ChannelStreamingStatusReporter(
        IChannel channel,
        string chatJid,
        StreamingStatusOptions options,
        Func<StreamStatusPhase, string> formatter)
    {
        this.channel = channel;
        this.chatJid = chatJid;
        this.options = options;
        this.formatter = formatter;
    }

    public ValueTask ObserveAsync(AgentStreamEvent streamEvent)
    {
        var phase = MapPhase(streamEvent.EventType);
        if (phase == StreamStatusPhase.None)
        {
            return ValueTask.CompletedTask;
        }

        lock (gate)
        {
            if (phase > pendingPhase)
            {
                pendingPhase = phase;
            }
        }

        return ValueTask.CompletedTask;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(options.EffectiveCheckInterval, cancellationToken).ConfigureAwait(false);

                StreamStatusPhase phaseToSend;
                lock (gate)
                {
                    if (!TryReserveNextStatusUnsafe(out phaseToSend))
                    {
                        continue;
                    }
                }

                await TryPublishAsync(phaseToSend, isCompleted: false, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!completed)
            {
                await TryPublishCompletionAsync().ConfigureAwait(false);
            }

            completed = true;
        }
    }

    private async Task TryPublishAsync(StreamStatusPhase phase, bool isCompleted, CancellationToken cancellationToken)
    {
        try
        {
            if (channel is ILiveActivityAwareChannel liveActivityAwareChannel)
            {
                await liveActivityAwareChannel.PublishLiveAsync(
                    chatJid,
                    BuildLiveActivity(phase, isCompleted),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (channel is IProgressAwareChannel progressAwareChannel)
            {
                await progressAwareChannel.SendProgressAsync(
                    chatJid,
                    liveId,
                    isCompleted ? null : formatter(phase),
                    isCompleted,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!isCompleted)
            {
                await channel.SendMessageAsync(chatJid, formatter(phase), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            NetbotLog.Info("orchestrator.streaming_status.failed", new Dictionary<string, object?>
            {
                ["jid"] = chatJid,
                ["phase"] = phase.ToString(),
                ["isCompleted"] = isCompleted,
                ["error"] = ex.Message
            });
        }
    }

    private Task TryPublishCompletionAsync()
    {
        var phase = sentPhase == StreamStatusPhase.None ? pendingPhase : sentPhase;
        if (phase == StreamStatusPhase.None)
        {
            return Task.CompletedTask;
        }

        return TryPublishAsync(phase, isCompleted: true, CancellationToken.None);
    }

    private bool TryReserveNextStatusUnsafe(out StreamStatusPhase phase)
    {
        phase = StreamStatusPhase.None;

        if (sentCount >= options.MaxMessages)
        {
            return false;
        }

        if (pendingPhase == StreamStatusPhase.None || pendingPhase == sentPhase)
        {
            return false;
        }

        if (elapsed.Elapsed < options.EffectiveInitialDelay)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        if (lastSentAt is not null && now - lastSentAt.Value < options.EffectiveMinInterval)
        {
            return false;
        }

        phase = pendingPhase;
        sentPhase = phase;
        lastSentAt = now;
        sentCount++;
        return true;
    }

    private ChannelLiveActivity BuildLiveActivity(StreamStatusPhase phase, bool isCompleted)
    {
        var text = isCompleted ? null : formatter(phase);
        return new ChannelLiveActivity(
            LiveId: liveId,
            Surface: "progress",
            Mode: "replace",
            State: isCompleted ? "completed" : sentCount == 1 ? "pending" : "running",
            Text: text,
            IconHint: ResolveIconHint(phase, isCompleted),
            Progress: null,
            FallbackText: text);
    }

    private static string ResolveIconHint(StreamStatusPhase phase, bool isCompleted)
    {
        if (isCompleted)
        {
            return "success";
        }

        return phase switch
        {
            StreamStatusPhase.Thinking => "thinking",
            StreamStatusPhase.Tooling => "tool",
            StreamStatusPhase.Drafting => "drafting",
            _ => "progress"
        };
    }

    private static StreamStatusPhase MapPhase(string? eventType)
    {
        return eventType switch
        {
            AgentStreamEventTypes.Reasoning or AgentStreamEventTypes.MessageStart or AgentStreamEventTypes.Status => StreamStatusPhase.Thinking,
            AgentStreamEventTypes.Tool => StreamStatusPhase.Tooling,
            AgentStreamEventTypes.Text => StreamStatusPhase.Drafting,
            _ => StreamStatusPhase.None
        };
    }
}