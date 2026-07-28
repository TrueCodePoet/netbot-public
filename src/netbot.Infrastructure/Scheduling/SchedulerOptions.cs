namespace netbot.Infrastructure.Scheduling;

public sealed record SchedulerOptions(
    TimeSpan PollInterval,
    string ResponsePrefix = "netbot",
    TimeSpan? MinWakeDelay = null,
    TimeSpan? TaskTimeout = null,
    TimeSpan? FailureBackoffCap = null,
    int MaxConsecutiveFailures = 5)
{
    public static SchedulerOptions Default { get; } = new(TimeSpan.FromSeconds(5), "netbot");

    public TimeSpan EffectiveMinWakeDelay => MinWakeDelay ?? TimeSpan.FromMilliseconds(250);

    public TimeSpan EffectiveTaskTimeout => TaskTimeout ?? TimeSpan.FromMinutes(5);

    public TimeSpan EffectiveFailureBackoffCap => FailureBackoffCap ?? TimeSpan.FromMinutes(15);
}
