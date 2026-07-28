using System.Text.RegularExpressions;
using netbot.Core.Skills;

namespace netbot.Infrastructure.Skills;

public sealed class AutoSkillPromptAugmentor : ISkillPromptAugmentor
{
    private static readonly Regex TokenRegex = new("[a-zA-Z0-9]+", RegexOptions.Compiled);
    private static readonly HashSet<string> StopWords =
    [
        "a", "an", "the", "to", "for", "and", "or", "of", "in", "on", "at", "is", "are", "be", "please",
        "me", "you", "it", "this", "that", "with", "from", "as", "by", "my", "your", "our", "their"
    ];

    private readonly string rootPath;
    private readonly SemaphoreSlim cacheLock = new(1, 1);
    private readonly TimeSpan cacheTtl;
    // Cache keyed by groupFolder (empty string = global-only). Per-folder expiry.
    private readonly Dictionary<string, (IReadOnlyList<SkillDefinitionLoader.SkillDefinition> Skills, DateTimeOffset ExpiresAt)> skillCache
        = new(StringComparer.Ordinal);

    public AutoSkillPromptAugmentor(string rootPath, TimeSpan? cacheTtl = null)
    {
        this.rootPath = rootPath;
        this.cacheTtl = cacheTtl ?? TimeSpan.FromSeconds(30);
    }

    public async Task<string> AugmentPromptAsync(string basePrompt, string intentText, string? groupFolder = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(basePrompt) || string.IsNullOrWhiteSpace(intentText))
        {
            return basePrompt;
        }

        var skills = await GetSkillsAsync(groupFolder);
        if (skills.Count == 0)
        {
            return basePrompt;
        }

        var selection = ExplainSelection(skills, intentText);
        if (!selection.Matched || selection.SelectedSkill is null)
        {
            return basePrompt;
        }

        var selectedSkill = skills.FirstOrDefault(skill =>
            string.Equals(skill.Name, selection.SelectedSkill, StringComparison.OrdinalIgnoreCase));
        if (selectedSkill is null)
        {
            return basePrompt;
        }

        var hint = BuildHint(selectedSkill);
        return hint + Environment.NewLine + basePrompt;
    }

    public async Task<SkillSelectionExplanation> ExplainSkillSelectionAsync(string intentText, string? groupFolder = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(intentText))
        {
            return new SkillSelectionExplanation(false, null, 0, 2, [], []);
        }

        var skills = await GetSkillsAsync(groupFolder);
        if (skills.Count == 0)
        {
            return new SkillSelectionExplanation(false, null, 0, 2, [], []);
        }

        return ExplainSelection(skills, intentText);
    }

    public async Task<IReadOnlyList<SkillManifestEntry>> GetSkillManifestAsync(string? groupFolder = null, CancellationToken cancellationToken = default)
    {
        var skills = await GetSkillsAsync(groupFolder);
        return [.. skills.Select(static skill => new SkillManifestEntry(
            Name: skill.Name,
            Description: skill.Description ?? string.Empty,
            Runtime: skill.Runtime?.ToString(),
            EntryPoint: skill.EntryPoint))];
    }

    private async Task<IReadOnlyList<SkillDefinitionLoader.SkillDefinition>> GetSkillsAsync(string? groupFolder = null)
    {
        var cacheKey = groupFolder ?? string.Empty;

        // Fast path — no lock needed if cache is hot.
        if (skillCache.TryGetValue(cacheKey, out var entry) && DateTimeOffset.UtcNow < entry.ExpiresAt)
        {
            return entry.Skills;
        }

        await cacheLock.WaitAsync();
        try
        {
            // Re-check after acquiring lock.
            if (skillCache.TryGetValue(cacheKey, out entry) && DateTimeOffset.UtcNow < entry.ExpiresAt)
            {
                return entry.Skills;
            }

            var skills = await SkillDefinitionLoader.LoadValidDefinitionsAsync(rootPath, groupFolder);
            skillCache[cacheKey] = (skills, DateTimeOffset.UtcNow.Add(cacheTtl));
            return skills;
        }
        finally
        {
            cacheLock.Release();
        }
    }

    private static SkillSelectionExplanation ExplainSelection(
        IReadOnlyList<SkillDefinitionLoader.SkillDefinition> skills,
        string intentText)
    {
        var intentTokens = Tokenize(intentText);
        if (intentTokens.Count == 0)
        {
            return new SkillSelectionExplanation(false, null, 0, 2, [], []);
        }

        SkillDefinitionLoader.SkillDefinition? best = null;
        var bestScore = 0;
        HashSet<string> bestMatches = [];
        var candidates = new List<SkillCandidateScore>();

        foreach (var skill in skills)
        {
            var keywords = BuildKeywords(skill);
            var matches = keywords.Where(keyword => intentTokens.Contains(keyword)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var overlap = matches.Count;
            var normalizedName = NormalizeName(skill.Name);
            var phraseBonus = intentText.Contains(normalizedName, StringComparison.OrdinalIgnoreCase) ? 3 : 0;
            var score = overlap + phraseBonus;

            candidates.Add(new SkillCandidateScore(skill.Name, score));

            if (score > bestScore)
            {
                bestScore = score;
                best = skill;
                bestMatches = matches;
            }
        }

        var matched = bestScore >= 2 && best is not null;
        return new SkillSelectionExplanation(
            Matched: matched,
            SelectedSkill: matched ? best!.Name : null,
            Score: bestScore,
            Threshold: 2,
            MatchedTokens: [.. bestMatches.OrderBy(value => value, StringComparer.OrdinalIgnoreCase)],
            Candidates: [.. candidates.OrderByDescending(value => value.Score).ThenBy(value => value.Skill, StringComparer.OrdinalIgnoreCase).Take(5)]);
    }

    private static HashSet<string> BuildKeywords(SkillDefinitionLoader.SkillDefinition skill)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddTokens(tokens, skill.Name);
        AddTokens(tokens, skill.Description);
        if (!string.IsNullOrWhiteSpace(skill.EntryPoint))
        {
            AddTokens(tokens, Path.GetFileNameWithoutExtension(skill.EntryPoint));
        }
        return tokens;
    }

    private static HashSet<string> Tokenize(string text)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddTokens(tokens, text);
        return tokens;
    }

    private static void AddTokens(HashSet<string> target, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        foreach (Match match in TokenRegex.Matches(text))
        {
            var token = match.Value.Trim().ToLowerInvariant();
            if (token.Length < 2)
            {
                continue;
            }

            if (StopWords.Contains(token))
            {
                continue;
            }

            target.Add(token);
        }
    }

    private static string BuildHint(SkillDefinitionLoader.SkillDefinition skill)
    {
        var lines = new List<string>
        {
            "[AUTO_SKILL_HINT]",
            $"name={skill.Name}"
        };

        if (skill.Runtime is null)
        {
            lines.Add("mode=instructions");
            lines.Add("Use this skill guidance to shape your approach for this request.");
        }
        else
        {
            lines.Add("mode=execute");
            lines.Add($"runtime={skill.Runtime}");
            if (!string.IsNullOrWhiteSpace(skill.EntryPoint))
            {
                lines.Add($"entryPoint={skill.EntryPoint}");
            }

            lines.Add("Use this skill as the primary execution path for this request when possible.");
        }

        lines.Add("[/AUTO_SKILL_HINT]");
        return string.Join(Environment.NewLine, lines);
    }

    private static string NormalizeName(string value)
    {
        return value.Replace('-', ' ').Replace('_', ' ');
    }

    public sealed record SkillSelectionExplanation(
        bool Matched,
        string? SelectedSkill,
        int Score,
        int Threshold,
        IReadOnlyList<string> MatchedTokens,
        IReadOnlyList<SkillCandidateScore> Candidates);

    public sealed record SkillCandidateScore(string Skill, int Score);
}
