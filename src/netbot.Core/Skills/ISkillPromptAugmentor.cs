namespace netbot.Core.Skills;

/// <summary>Single skill entry for the agent's skills manifest.</summary>
public sealed record SkillManifestEntry(string Name, string Description, string? Runtime, string? EntryPoint);

public interface ISkillPromptAugmentor
{
    /// <summary>
    /// Inspects <paramref name="intentText"/> and, when a skill matches, prepends an
    /// <c>[AUTO_SKILL_HINT]</c> block to <paramref name="basePrompt"/>.
    /// Pass <paramref name="groupFolder"/> to include per-group skills alongside globals.
    /// </summary>
    Task<string> AugmentPromptAsync(string basePrompt, string intentText, string? groupFolder = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns all available skills for injecting a manifest into the agent system prompt.
    /// Pass <paramref name="groupFolder"/> to merge per-group skills with global ones.
    /// Default returns an empty list (backward compat).
    /// </summary>
    Task<IReadOnlyList<SkillManifestEntry>> GetSkillManifestAsync(string? groupFolder = null, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<SkillManifestEntry>>([]);
}
