using netbot.Infrastructure.Skills;

namespace netbot.Infrastructure.Tests;

public sealed class AutoSkillPromptAugmentorTests
{
    [Fact]
    public async Task AugmentPromptAsync_PrependsHintWhenIntentMatchesSkill()
    {
        var root = CreateTempRoot();
        try
        {
            var skillDir = Path.Combine(root, "skills", "digest-skill");
            Directory.CreateDirectory(skillDir);
            var entryPoint = Path.Combine(skillDir, "digest.py");
            await File.WriteAllTextAsync(entryPoint, "print('digest')\n");
            await File.WriteAllTextAsync(
                Path.Combine(skillDir, "SKILL.md"),
                """
                ---
                name: digest-report
                description: Generate weekly digest report summary
                runtime: python
                entryPoint: digest.py
                ---

                # Digest Report
                """);

            var augmentor = new AutoSkillPromptAugmentor(root, TimeSpan.FromMinutes(5));
            var prompt = "<messages><message sender=\"user\">please generate a weekly digest report</message></messages>";
            var augmented = await augmentor.AugmentPromptAsync(prompt, "please generate a weekly digest report");

            Assert.Contains("[AUTO_SKILL_HINT]", augmented, StringComparison.Ordinal);
            Assert.Contains("name=digest-report", augmented, StringComparison.Ordinal);
            Assert.Contains(prompt, augmented, StringComparison.Ordinal);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task AugmentPromptAsync_LeavesPromptUnchangedWhenNoSkillMatch()
    {
        var root = CreateTempRoot();
        try
        {
            var skillDir = Path.Combine(root, "skills", "digest-skill");
            Directory.CreateDirectory(skillDir);
            var entryPoint = Path.Combine(skillDir, "digest.py");
            await File.WriteAllTextAsync(entryPoint, "print('digest')\n");
            await File.WriteAllTextAsync(
                Path.Combine(skillDir, "SKILL.md"),
                """
                ---
                name: digest-report
                description: Generate weekly digest report summary
                runtime: python
                entryPoint: digest.py
                ---
                """);

            var augmentor = new AutoSkillPromptAugmentor(root, TimeSpan.FromMinutes(5));
            var prompt = "<messages><message sender=\"user\">tell me a joke</message></messages>";
            var augmented = await augmentor.AugmentPromptAsync(prompt, "tell me a joke");

            Assert.Equal(prompt, augmented);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task ExplainSkillSelectionAsync_ReturnsMatchedSkillAndCandidates()
    {
        var root = CreateTempRoot();
        try
        {
            var digestDir = Path.Combine(root, "skills", "digest-skill");
            Directory.CreateDirectory(digestDir);
            await File.WriteAllTextAsync(Path.Combine(digestDir, "digest.py"), "print('digest')\n");
            await File.WriteAllTextAsync(
                Path.Combine(digestDir, "SKILL.md"),
                """
                ---
                name: digest-report
                description: weekly digest report summary
                runtime: python
                entryPoint: digest.py
                ---
                """);

            var weatherDir = Path.Combine(root, "skills", "weather-skill");
            Directory.CreateDirectory(weatherDir);
            await File.WriteAllTextAsync(Path.Combine(weatherDir, "weather.py"), "print('weather')\n");
            await File.WriteAllTextAsync(
                Path.Combine(weatherDir, "SKILL.md"),
                """
                ---
                name: weather-lookup
                description: weather forecast checker
                runtime: python
                entryPoint: weather.py
                ---
                """);

            var augmentor = new AutoSkillPromptAugmentor(root, TimeSpan.FromMinutes(5));
            var explanation = await augmentor.ExplainSkillSelectionAsync("please build a weekly digest report");

            Assert.True(explanation.Matched);
            Assert.Equal("digest-report", explanation.SelectedSkill);
            Assert.True(explanation.Score >= explanation.Threshold);
            Assert.Contains("digest", explanation.MatchedTokens, StringComparer.OrdinalIgnoreCase);
            Assert.True(explanation.Candidates.Count >= 2);
            Assert.Equal("digest-report", explanation.Candidates[0].Skill);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    private static string CreateTempRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), $"netbot-auto-skill-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void SafeDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
