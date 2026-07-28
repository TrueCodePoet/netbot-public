using netbot.App;

namespace netbot.Integration.Tests;

public sealed class ProcessLockFileTests
{
    [Fact]
    public void Acquire_WritesLockFile()
    {
        var root = CreateTempRoot();
        try
        {
            using var lf = ProcessLockFile.Acquire(root);
            Assert.True(File.Exists(Path.Combine(root, "data", "netbot.pid")));
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public void Release_DeletesLockFile()
    {
        var root = CreateTempRoot();
        try
        {
            var lf = ProcessLockFile.Acquire(root);
            lf.Release();
            Assert.False(File.Exists(Path.Combine(root, "data", "netbot.pid")));
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public void Acquire_ThrowsWhenAliveLockExists()
    {
        var root = CreateTempRoot();
        try
        {
            using var first = ProcessLockFile.Acquire(root);
            // Attempting a second acquire should fail — same process is counted as alive.
            Assert.Throws<ProcessLockFileException>(() => ProcessLockFile.Acquire(root));
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public void Acquire_Force_OverridesExistingLock()
    {
        var root = CreateTempRoot();
        try
        {
            using var first = ProcessLockFile.Acquire(root);
            // force=true should succeed even when live lock is held.
            using var second = ProcessLockFile.Acquire(root, force: true);
            Assert.True(File.Exists(Path.Combine(root, "data", "netbot.pid")));
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public void Acquire_OverridesStaleLockFromDeadPid()
    {
        var root = CreateTempRoot();
        try
        {
            // Write a lock with a PID that no longer exists.
            var dataDir = Path.Combine(root, "data");
            Directory.CreateDirectory(dataDir);
            var stalePayload = """{"Pid":999999999,"StartTime":null,"CreatedAt":"2020-01-01T00:00:00+00:00"}""";
            File.WriteAllText(Path.Combine(dataDir, "netbot.pid"), stalePayload);

            // Should succeed because PID 999999999 is dead.
            using var lf = ProcessLockFile.Acquire(root);
            Assert.True(File.Exists(Path.Combine(root, "data", "netbot.pid")));
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public void Dispose_ReleasesLock()
    {
        var root = CreateTempRoot();
        try
        {
            var lockPath = Path.Combine(root, "data", "netbot.pid");
            using (ProcessLockFile.Acquire(root))
            {
                Assert.True(File.Exists(lockPath));
            }
            Assert.False(File.Exists(lockPath));
        }
        finally
        {
            SafeDelete(root);
        }
    }

    // -------------------------------------------------------------------------

    private static string CreateTempRoot() =>
        Directory.CreateTempSubdirectory("netbot_lock_test_").FullName;

    private static void SafeDelete(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { /* best-effort */ }
    }
}
