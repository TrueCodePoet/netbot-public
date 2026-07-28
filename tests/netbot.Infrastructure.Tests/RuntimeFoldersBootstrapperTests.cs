using netbot.Core.Hosting;
using netbot.Infrastructure.Hosting;

namespace netbot.Infrastructure.Tests;

public sealed class RuntimeFoldersBootstrapperTests
{
    [Fact]
    public async Task EnsureAsync_CreatesExpectedNanoClawCompatibleFolders()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-bootstrapper-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var bootstrapper = new RuntimeFoldersBootstrapper();
            await bootstrapper.EnsureAsync(new RuntimeFoldersOptions(root, "main"));

            Assert.True(Directory.Exists(Path.Combine(root, "groups")));
            Assert.True(Directory.Exists(Path.Combine(root, "store")));
            Assert.True(Directory.Exists(Path.Combine(root, "data", "sessions", "main")));
            Assert.True(Directory.Exists(Path.Combine(root, "data", "ipc", "main", "messages")));
            Assert.True(Directory.Exists(Path.Combine(root, "data", "ipc", "main", "tasks")));
            Assert.True(Directory.Exists(Path.Combine(root, "data", "ipc", "main", "input")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SeedGroupWorkspaceAsync_DoesNotRecreateDeletedDefaultFilesForExistingWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-bootstrapper-tests", Guid.NewGuid().ToString("N"));
        var group = Path.Combine(root, "groups", "existing");
        Directory.CreateDirectory(group);
        await File.WriteAllTextAsync(Path.Combine(group, "IDENTITY.md"), "custom identity");

        try
        {
            var bootstrapper = new RuntimeFoldersBootstrapper();
            await bootstrapper.SeedGroupWorkspaceAsync(root, "existing");

            Assert.False(File.Exists(Path.Combine(group, "AGENTS.md")));
            Assert.False(File.Exists(Path.Combine(group, "TOOLS.md")));
            Assert.Equal("custom identity", await File.ReadAllTextAsync(Path.Combine(group, "IDENTITY.md")));
            Assert.True(Directory.Exists(Path.Combine(group, "memory")));
            Assert.True(Directory.Exists(Path.Combine(group, "skills")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SeedGroupWorkspaceAsync_NormalizesUnixPermissionsForExistingWorkspaceFiles()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "netbot-bootstrapper-tests", Guid.NewGuid().ToString("N"));
        var group = Path.Combine(root, "groups", "existing");
        var memoryDirectory = Path.Combine(group, "memory");
        var memoryFile = Path.Combine(group, "MEMORY.md");
        Directory.CreateDirectory(memoryDirectory);
        await File.WriteAllTextAsync(memoryFile, "durable memory");

        File.SetUnixFileMode(group,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        File.SetUnixFileMode(memoryDirectory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        File.SetUnixFileMode(memoryFile,
            UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead |
            UnixFileMode.OtherRead);

        try
        {
            var bootstrapper = new RuntimeFoldersBootstrapper();
            await bootstrapper.SeedGroupWorkspaceAsync(root, "existing");

            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute,
                File.GetUnixFileMode(memoryDirectory));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite,
                File.GetUnixFileMode(memoryFile));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}