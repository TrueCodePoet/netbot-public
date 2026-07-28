using netbot.Core.Skills;
using netbot.Infrastructure.Skills;

namespace netbot.Infrastructure.Tests;

public sealed class SkillDefinitionLoaderTests
{
    [Fact]
    public async Task LoadValidDefinitionsAsync_LoadsJsonAndTextSkillDefinitions()
    {
        var root = CreateTempRoot();
        try
        {
            var skillsDir = Path.Combine(root, "skills");
            Directory.CreateDirectory(skillsDir);

            var jsonSkillDir = Path.Combine(skillsDir, "json-skill");
            Directory.CreateDirectory(jsonSkillDir);
            var jsonEntry = Path.Combine(jsonSkillDir, "echo.py");
            await File.WriteAllTextAsync(jsonEntry, "print('ok')\n");
            await File.WriteAllTextAsync(
                Path.Combine(jsonSkillDir, "manifest.json"),
                """
                {
                  "name": "json-echo",
                  "runtime": "python",
                  "entryPoint": "echo.py",
                  "workingDirectory": ".",
                  "timeoutSeconds": 10
                }
                """);

            var textSkillDir = Path.Combine(skillsDir, "text-skill");
            Directory.CreateDirectory(textSkillDir);
            var textEntry = Path.Combine(textSkillDir, "echo.ts");
            await File.WriteAllTextAsync(textEntry, "console.log('ok')\n");
            await File.WriteAllTextAsync(
                Path.Combine(textSkillDir, "SKILL.md"),
                """
                ---
                name: text-echo
                runtime: typescript
                entryPoint: echo.ts
                timeoutSeconds: 20
                ---

                # Text Echo
                """);

            var definitions = await SkillDefinitionLoader.LoadValidDefinitionsAsync(root);

            Assert.Equal(2, definitions.Count);
            Assert.Contains(definitions, value => value.Name == "json-echo" && value.Source == SkillDefinitionLoader.SkillDefinitionSource.JsonManifest);
            Assert.Contains(definitions, value => value.Name == "text-echo" && value.Source == SkillDefinitionLoader.SkillDefinitionSource.TextSkill);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task ValidateAsync_ReportsMissingEntryPointForTextSkill()
    {
        var root = CreateTempRoot();
        try
        {
            var skillDir = Path.Combine(root, "skills", "broken-skill");
            Directory.CreateDirectory(skillDir);
            await File.WriteAllTextAsync(
                Path.Combine(skillDir, "SKILL.md"),
                """
                ---
                name: broken
                runtime: python
                entryPoint: missing.py
                ---
                """);

            var report = await SkillDefinitionLoader.ValidateAsync(root);

            Assert.Equal(1, report.TotalFiles);
            Assert.Equal(0, report.ValidFiles);
            Assert.Equal(1, report.InvalidFiles);
            Assert.Contains(report.Issues, issue => issue.Code == "entrypoint_not_found");
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task LoadValidDefinitionsAsync_TextSkillUsesFolderNameAndHeadingFallback()
    {
        var root = CreateTempRoot();
        try
        {
            var skillDir = Path.Combine(root, "skills", "fallback-skill");
            Directory.CreateDirectory(skillDir);
            var entryPoint = Path.Combine(skillDir, "run.csproj");
            await File.WriteAllTextAsync(entryPoint, "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");

            await File.WriteAllTextAsync(
                Path.Combine(skillDir, "SKILL.md"),
                """
                ---
                runtime: dotnet
                entryPoint: run.csproj
                ---

                # Fallback Skill Heading
                """);

            var definitions = await SkillDefinitionLoader.LoadValidDefinitionsAsync(root);
            var definition = Assert.Single(definitions);

            Assert.Equal("fallback-skill", definition.Name);
            Assert.Equal("Fallback Skill Heading", definition.Description);
            Assert.Equal(ScriptRuntimeKind.DotNet, definition.Runtime);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task ValidateAsync_IgnoresBuildOutputJsonFiles()
    {
        var root = CreateTempRoot();
        try
        {
            var skillDir = Path.Combine(root, "skills", "clean-skill");
            Directory.CreateDirectory(skillDir);
            var entry = Path.Combine(skillDir, "echo.py");
            await File.WriteAllTextAsync(entry, "print('ok')\n");

            await File.WriteAllTextAsync(
                Path.Combine(skillDir, "manifest.json"),
                """
                {
                  "name": "clean-skill",
                  "runtime": "python",
                  "entryPoint": "echo.py",
                  "workingDirectory": ".",
                  "timeoutSeconds": 10
                }
                """);

            var ignoredBinDir = Path.Combine(skillDir, "bin", "Debug", "net10.0");
            Directory.CreateDirectory(ignoredBinDir);
            await File.WriteAllTextAsync(Path.Combine(ignoredBinDir, "noise.json"), "{}\n");

            var ignoredObjDir = Path.Combine(skillDir, "obj");
            Directory.CreateDirectory(ignoredObjDir);
            await File.WriteAllTextAsync(Path.Combine(ignoredObjDir, "noise.json"), "{}\n");

            var report = await SkillDefinitionLoader.ValidateAsync(root);

            Assert.Equal(1, report.TotalFiles);
            Assert.Equal(1, report.ValidFiles);
            Assert.Equal(0, report.InvalidFiles);
            Assert.Empty(report.Issues);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task LoadValidDefinitionsAsync_TextSkillCanBeInstructionOnly()
    {
        var root = CreateTempRoot();
        try
        {
            var skillDir = Path.Combine(root, "skills", "guide-skill");
            Directory.CreateDirectory(skillDir);

            await File.WriteAllTextAsync(
                Path.Combine(skillDir, "SKILL.md"),
                """
                ---
                name: guide-skill
                description: Provide guidance for deployment workflows
                ---

                # Guide Skill

                Use this skill to guide deployment planning.
                """);

            var report = await SkillDefinitionLoader.ValidateAsync(root);
            var definitions = await SkillDefinitionLoader.LoadValidDefinitionsAsync(root);
            var definition = Assert.Single(definitions);

            Assert.Equal(1, report.ValidFiles);
            Assert.Equal(0, report.InvalidFiles);
            Assert.Equal("guide-skill", definition.Name);
            Assert.Null(definition.Runtime);
            Assert.Null(definition.EntryPoint);
            Assert.Null(definition.WorkingDirectory);
            Assert.Equal(SkillDefinitionLoader.SkillDefinitionSource.TextSkill, definition.Source);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task LoadValidDefinitionsAsync_WithGroupFolder_MergesGlobalAndGroupSkills()
    {
        var root = CreateTempRoot();
        try
        {
            // Global skill
            var globalDir = Path.Combine(root, "skills", "global-skill");
            Directory.CreateDirectory(globalDir);
            var globalEntry = Path.Combine(globalDir, "run.py");
            await File.WriteAllTextAsync(globalEntry, "print('global')\n");
            await File.WriteAllTextAsync(
                Path.Combine(globalDir, "manifest.json"),
                """
                {
                  "name": "global-skill",
                  "runtime": "python",
                  "entryPoint": "run.py",
                  "timeoutSeconds": 5
                }
                """);

            // Per-group skill
            var groupSkillDir = Path.Combine(root, "groups", "alpha", "skills", "alpha-skill");
            Directory.CreateDirectory(groupSkillDir);
            var groupEntry = Path.Combine(groupSkillDir, "run.ts");
            await File.WriteAllTextAsync(groupEntry, "console.log('alpha')\n");
            await File.WriteAllTextAsync(
                Path.Combine(groupSkillDir, "SKILL.md"),
                """
                ---
                name: alpha-skill
                runtime: typescript
                entryPoint: run.ts
                timeoutSeconds: 10
                ---

                # Alpha Skill
                """);

            var definitions = await SkillDefinitionLoader.LoadValidDefinitionsAsync(root, "alpha");

            Assert.Equal(2, definitions.Count);
            Assert.Contains(definitions, d => d.Name == "global-skill");
            Assert.Contains(definitions, d => d.Name == "alpha-skill");
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task LoadValidDefinitionsAsync_WithoutGroupFolder_LoadsGlobalOnly()
    {
        var root = CreateTempRoot();
        try
        {
            // Global skill
            var globalDir = Path.Combine(root, "skills", "global-skill");
            Directory.CreateDirectory(globalDir);
            var globalEntry = Path.Combine(globalDir, "run.py");
            await File.WriteAllTextAsync(globalEntry, "print('global')\n");
            await File.WriteAllTextAsync(
                Path.Combine(globalDir, "manifest.json"),
                """{"name":"global-skill","runtime":"python","entryPoint":"run.py","timeoutSeconds":5}""");

            // Per-group skill (should NOT appear)
            var groupSkillDir = Path.Combine(root, "groups", "alpha", "skills", "alpha-skill");
            Directory.CreateDirectory(groupSkillDir);
            var groupEntry = Path.Combine(groupSkillDir, "run.ts");
            await File.WriteAllTextAsync(groupEntry, "console.log('alpha')\n");
            await File.WriteAllTextAsync(
                Path.Combine(groupSkillDir, "SKILL.md"),
                """
                ---
                name: alpha-skill
                runtime: typescript
                entryPoint: run.ts
                timeoutSeconds: 10
                ---
                """);

            var definitions = await SkillDefinitionLoader.LoadValidDefinitionsAsync(root);

            Assert.Single(definitions);
            Assert.Contains(definitions, d => d.Name == "global-skill");
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task LoadValidDefinitionsAsync_WithGroupFolder_MissingGroupSkillsDir_ReturnsGlobalOnly()
    {
        var root = CreateTempRoot();
        try
        {
            var globalDir = Path.Combine(root, "skills", "global-skill");
            Directory.CreateDirectory(globalDir);
            var entry = Path.Combine(globalDir, "run.py");
            await File.WriteAllTextAsync(entry, "print('ok')\n");
            await File.WriteAllTextAsync(
                Path.Combine(globalDir, "manifest.json"),
                """{"name":"global-skill","runtime":"python","entryPoint":"run.py","timeoutSeconds":5}""");

            // no groups/beta/skills/ dir — should not crash
            var definitions = await SkillDefinitionLoader.LoadValidDefinitionsAsync(root, "beta");

            Assert.Single(definitions);
            Assert.Equal("global-skill", definitions[0].Name);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    private static string CreateTempRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), $"netbot-skill-loader-tests-{Guid.NewGuid():N}");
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
