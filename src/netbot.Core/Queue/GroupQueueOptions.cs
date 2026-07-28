namespace netbot.Core.Queue;

public sealed record GroupQueueOptions(
    int MaxConcurrentGroups = 4,
    int MaxMessageRetries = 5,
    TimeSpan BaseRetryDelay = default,
    // Debounce window: hold a run for this long after the first message arrives so that
    // burst messages from the same user land in a single turn. Default: 250 ms.
    TimeSpan MessageDebounce = default)
{
    public TimeSpan EffectiveBaseRetryDelay => BaseRetryDelay == default ? TimeSpan.FromSeconds(5) : BaseRetryDelay;

    public TimeSpan EffectiveMessageDebounce => MessageDebounce == default ? TimeSpan.FromMilliseconds(250) : MessageDebounce;
}
