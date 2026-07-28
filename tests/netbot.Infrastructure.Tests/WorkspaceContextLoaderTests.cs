using netbot.Core.Workspace;
using netbot.Infrastructure.Workspace;

namespace netbot.Infrastructure.Tests;

public sealed class WorkspaceContextLoaderTests
{
    // ─── LoadAsync — empty / missing workspace ─────────────────────────────

    [Fact]
    public async Task LoadAsync_GroupFolderDoesNotExist_ReturnsEmpty()
    {
        var root = CreateRoot();
        try
        {
            var loader = new WorkspaceContextLoader(root);
            var result = await loader.LoadAsync("nonexistent-group");

            Assert.True(result.IsEmpty);
            Assert.False(result.HasSoulFile);
            Assert.False(result.BootstrapConsumed);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task LoadAsync_EmptyGroupFolder_ReturnsEmpty()
    {
        var root = CreateRoot();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "groups", "test-group"));
            var loader = new WorkspaceContextLoader(root);
            var result = await loader.LoadAsync("test-group");

            Assert.True(result.IsEmpty);
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ─── Core file loading ─────────────────────────────────────────────────

    [Fact]
    public async Task LoadAsync_LoadsCoreFiles_InOrder()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "AGENTS.md", "## Operating instructions");
            WriteFile(group, "SOUL.md", "## Persona");
            WriteFile(group, "USER.md", "## User profile");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha");

            var names = result.Files.Select(static f => f.Name).ToArray();
            Assert.Contains("AGENTS.md", names);
            Assert.Contains("SOUL.md", names);
            Assert.Contains("USER.md", names);
            // Should be in canonical order: AGENTS, SOUL, IDENTITY, USER, TOOLS
            Assert.True(Array.IndexOf(names, "AGENTS.md") < Array.IndexOf(names, "SOUL.md"));
            Assert.True(Array.IndexOf(names, "SOUL.md") < Array.IndexOf(names, "USER.md"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task LoadAsync_SoulFile_SetsSoulFlag()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "SOUL.md", "Be a helpful assistant.");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha");

            Assert.True(result.HasSoulFile);
            Assert.Single(result.Files, f => f.Name == "SOUL.md");
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task LoadAsync_EmptyFile_Skipped()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "AGENTS.md", "   \n   ");   // whitespace-only
            WriteFile(group, "SOUL.md", "Real content");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha");

            Assert.DoesNotContain(result.Files, f => f.Name == "AGENTS.md");
            Assert.Contains(result.Files, f => f.Name == "SOUL.md");
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ─── Truncation ────────────────────────────────────────────────────────

    [Fact]
    public async Task LoadAsync_LargeFile_TruncatedAtLimit()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            var bigContent = new string('x', 500);
            WriteFile(group, "AGENTS.md", bigContent);

            var result = await new WorkspaceContextLoader(root, maxCharsPerFile: 100).LoadAsync("alpha");

            var file = Assert.Single(result.Files, f => f.Name == "AGENTS.md");
            Assert.True(file.Truncated);
            Assert.Contains("[... truncated ...]", file.Content, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task LoadAsync_FileAtLimit_NotTruncated()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            var content = new string('y', 100);
            WriteFile(group, "USER.md", content);

            var result = await new WorkspaceContextLoader(root, maxCharsPerFile: 100).LoadAsync("alpha");

            var file = Assert.Single(result.Files, f => f.Name == "USER.md");
            Assert.False(file.Truncated);
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ─── BOOTSTRAP.md (one-shot) ───────────────────────────────────────────

    [Fact]
    public async Task LoadAsync_BootstrapFile_ConsumedAndDeleted()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "BOOTSTRAP.md", "First run ritual.");

            var loader = new WorkspaceContextLoader(root);
            var result = await loader.LoadAsync("alpha");

            // Returned in this run.
            Assert.True(result.BootstrapConsumed);
            Assert.Contains(result.Files, f => f.Name == "BOOTSTRAP.md");

            // Deleted — second load should not include it.
            var result2 = await loader.LoadAsync("alpha");
            Assert.False(result2.BootstrapConsumed);
            Assert.DoesNotContain(result2.Files, f => f.Name == "BOOTSTRAP.md");
            Assert.False(File.Exists(Path.Combine(group, "BOOTSTRAP.md")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ─── HEARTBEAT.md (scheduled tasks only) ──────────────────────────────

    [Fact]
    public async Task LoadAsync_HeartbeatFile_ExcludedFromRegularTurn()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "HEARTBEAT.md", "Check calendar.");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha", isScheduledTask: false);

            Assert.DoesNotContain(result.Files, f => f.Name == "HEARTBEAT.md");
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task LoadAsync_HeartbeatFile_IncludedForScheduledTask()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "HEARTBEAT.md", "Check calendar.");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha", isScheduledTask: true);

            Assert.Contains(result.Files, f => f.Name == "HEARTBEAT.md");
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ─── Daily memory ──────────────────────────────────────────────────────

    [Fact]
    public async Task LoadAsync_TodayMemory_Loaded()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            var memDir = Path.Combine(group, "memory");
            Directory.CreateDirectory(memDir);
            var today = DateTimeOffset.UtcNow.Date;
            File.WriteAllText(Path.Combine(memDir, $"{today:yyyy-MM-dd}.md"), "Today's notes.");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha");

            Assert.Contains(result.Files, f => f.Name.StartsWith("memory/", StringComparison.Ordinal));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task LoadAsync_YesterdayMemory_Loaded()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            var memDir = Path.Combine(group, "memory");
            Directory.CreateDirectory(memDir);
            var yesterday = DateTimeOffset.UtcNow.Date.AddDays(-1);
            File.WriteAllText(Path.Combine(memDir, $"{yesterday:yyyy-MM-dd}.md"), "Yesterday's notes.");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha");

            Assert.Contains(result.Files, f => f.Name == $"memory/{yesterday:yyyy-MM-dd}.md");
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task LoadAsync_NoMemoryDirectory_DoesNotThrow()
    {
        var root = CreateRoot();
        try
        {
            CreateGroupDir(root, "alpha");
            // Note: no memory/ dir created.

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha");

            // Should return empty without throwing.
            Assert.True(result.IsEmpty);
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ─── MEMORY.md (durable flat memory — OpenClaw parity) ────────────────

    [Fact]
    public async Task LoadAsync_MemoryMdFile_Loaded()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "MEMORY.md", "Long-term memory: user likes cats.");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha");

            Assert.Contains(result.Files, f => f.Name == "MEMORY.md");
            Assert.Equal("Long-term memory: user likes cats.",
                result.Files.First(f => f.Name == "MEMORY.md").Content);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task LoadAsync_LowercaseMemoryMdFile_Loaded()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            // "memory.md" should be treated as the same slot when MEMORY.md absent.
            WriteFile(group, "memory.md", "Long-term memory: user prefers dark mode.");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha");

            // Either MEMORY.md or memory.md should appear; at least one must be present.
            var hasMem = result.Files.Any(f =>
                f.Name.Equals("MEMORY.md", StringComparison.OrdinalIgnoreCase) ||
                f.Name.Equals("memory.md", StringComparison.OrdinalIgnoreCase));
            Assert.True(hasMem);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task LoadAsync_MemoryMdNotLoadedForSubAgent()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "AGENTS.md", "Instructions.");
            WriteFile(group, "TOOLS.md", "Tools.");
            WriteFile(group, "MEMORY.md", "Private memory.");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha", isSubAgent: true);

            Assert.DoesNotContain(result.Files, f =>
                f.Name.Equals("MEMORY.md", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ─── Sub-agent filtering (OpenClaw SUBAGENT_BOOTSTRAP_ALLOWLIST parity) ──

    [Fact]
    public async Task LoadAsync_SubAgent_OnlyReceivesAgentsAndTools()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "AGENTS.md", "Operating instructions.");
            WriteFile(group, "SOUL.md", "Persona.");
            WriteFile(group, "IDENTITY.md", "Identity.");
            WriteFile(group, "USER.md", "User profile.");
            WriteFile(group, "TOOLS.md", "Available tools.");
            WriteFile(group, "RULES.md", "Behavior rules.");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha", isSubAgent: true);

            var names = result.Files.Select(f => f.Name).ToArray();
            Assert.Contains("AGENTS.md", names);
            Assert.Contains("TOOLS.md", names);
            Assert.DoesNotContain("SOUL.md", names);
            Assert.DoesNotContain("IDENTITY.md", names);
            Assert.DoesNotContain("USER.md", names);
            Assert.DoesNotContain("RULES.md", names);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task LoadAsync_SubAgent_BootstrapNotConsumedOrDeleted()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "BOOTSTRAP.md", "First-run ritual.");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha", isSubAgent: true);

            Assert.False(result.BootstrapConsumed);
            Assert.DoesNotContain(result.Files, f => f.Name == "BOOTSTRAP.md");
            // File must still exist — sub-agents must not consume the bootstrap.
            Assert.True(File.Exists(Path.Combine(group, "BOOTSTRAP.md")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task LoadAsync_SubAgent_HasSoulFile_AlwaysFalse()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "SOUL.md", "Persona.");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha", isSubAgent: true);

            // Sub-agents skip SOUL.md, so HasSoulFile is always false for sub-agent loads.
            Assert.False(result.HasSoulFile);
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ─── Extra .md file scanning ───────────────────────────────────────────

    [Fact]
    public async Task LoadAsync_ExtraFiles_LoadedAlphabetically()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "AGENTS.md", "Instructions.");
            WriteFile(group, "RULES.md", "These are the rules.");
            WriteFile(group, "DECISION_OS.md", "Decision framework.");
            WriteFile(group, "PROMPTS.md", "Prompts library.");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha");

            var names = result.Files.Select(f => f.Name).ToArray();
            Assert.Contains("RULES.md", names);
            Assert.Contains("DECISION_OS.md", names);
            Assert.Contains("PROMPTS.md", names);

            // Extra files should be sorted alphabetically.
            var extraIdx = Array.IndexOf(names, "DECISION_OS.md");
            var promptsIdx = Array.IndexOf(names, "PROMPTS.md");
            var rulesIdx = Array.IndexOf(names, "RULES.md");
            Assert.True(extraIdx < promptsIdx);
            Assert.True(promptsIdx < rulesIdx);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task LoadAsync_ExtraFiles_NoDuplicatesForReservedNames()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "AGENTS.md", "Instructions.");
            WriteFile(group, "SOUL.md", "Persona.");
            WriteFile(group, "TOOLS.md", "Tools.");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha");

            // Reserved files must appear exactly once even with scanExtraFiles=true.
            Assert.Equal(1, result.Files.Count(f => f.Name == "AGENTS.md"));
            Assert.Equal(1, result.Files.Count(f => f.Name == "SOUL.md"));
            Assert.Equal(1, result.Files.Count(f => f.Name == "TOOLS.md"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task LoadAsync_ExtraFiles_Skipped_WhenScanExtraFilesFalse()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "AGENTS.md", "Instructions.");
            WriteFile(group, "RULES.md", "Rules that should not be auto-loaded.");

            var loader = new WorkspaceContextLoader(root, scanExtraFiles: false);
            var result = await loader.LoadAsync("alpha");

            Assert.DoesNotContain(result.Files, f => f.Name == "RULES.md");
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task LoadAsync_ExtraFiles_NotLoadedForSubAgent()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "alpha");
            WriteFile(group, "AGENTS.md", "Instructions.");
            WriteFile(group, "RULES.md", "Extra rules.");

            var result = await new WorkspaceContextLoader(root).LoadAsync("alpha", isSubAgent: true);

            // Sub-agents never receive extra scanned files.
            Assert.DoesNotContain(result.Files, f => f.Name == "RULES.md");
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ─── IRuntimeFoldersBootstrapper.SeedGroupWorkspaceAsync ──────────────

    [Fact]
    public async Task SeedGroupWorkspace_CreatesDefaultFilesAndMemoryDir()
    {
        var root = CreateRoot();
        try
        {
            var bootstrapper = new netbot.Infrastructure.Hosting.RuntimeFoldersBootstrapper();
            await bootstrapper.SeedGroupWorkspaceAsync(root, "new-group");

            var group = Path.Combine(root, "groups", "new-group");
            Assert.True(File.Exists(Path.Combine(group, "AGENTS.md")));
            Assert.True(File.Exists(Path.Combine(group, "SOUL.md")));
            Assert.True(File.Exists(Path.Combine(group, "IDENTITY.md")));
            Assert.True(File.Exists(Path.Combine(group, "USER.md")));
            Assert.True(File.Exists(Path.Combine(group, "TOOLS.md")));
            Assert.True(Directory.Exists(Path.Combine(group, "memory")));
            Assert.True(Directory.Exists(Path.Combine(group, "skills")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task SeedGroupWorkspace_DoesNotOverwriteExistingFiles()
    {
        var root = CreateRoot();
        try
        {
            var group = CreateGroupDir(root, "existing-group");
            WriteFile(group, "AGENTS.md", "My custom instructions.");

            var bootstrapper = new netbot.Infrastructure.Hosting.RuntimeFoldersBootstrapper();
            await bootstrapper.SeedGroupWorkspaceAsync(root, "existing-group");

            var content = await File.ReadAllTextAsync(Path.Combine(group, "AGENTS.md"));
            Assert.Equal("My custom instructions.", content);
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ─── Helpers ───────────────────────────────────────────────────────────

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-workspace-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static string CreateGroupDir(string root, string name)
    {
        var path = Path.Combine(root, "groups", name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void WriteFile(string dir, string name, string content) =>
        File.WriteAllText(Path.Combine(dir, name), content, System.Text.Encoding.UTF8);

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
