using System.Diagnostics;
using System.Text.Json;

namespace netbot.App;

/// <summary>
/// PID-file singleton guard: ensures only one netbot run loop executes per data directory.
/// On startup it writes the current PID; if a live process holds the lock, startup fails fast.
/// Stale locks (dead process) are overwritten automatically.
/// The lock file is removed on normal exit; if the process is killed the next startup detects
/// the dead PID and clears it.
/// </summary>
public sealed class ProcessLockFile : IDisposable
{
    private readonly string lockPath;
    private bool released;

    private ProcessLockFile(string lockPath)
    {
        this.lockPath = lockPath;
    }

    public string LockPath => lockPath;

    /// <summary>
    /// Acquires the instance lock for <paramref name="rootPath"/>.
    /// Throws <see cref="ProcessLockFileException"/> if another live process holds the lock.
    /// Pass <paramref name="force"/> = true to evict any existing lock regardless.
    /// </summary>
    public static ProcessLockFile Acquire(string rootPath, bool force = false)
    {
        var lockPath = ResolveLockPath(rootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);

        if (!force && File.Exists(lockPath))
        {
            var existing = TryReadPayload(lockPath);
            if (existing is not null && IsProcessAlive(existing.Value.Pid, existing.Value.StartTime))
            {
                throw new ProcessLockFileException(
                    $"netbot is already running (pid {existing.Value.Pid}). " +
                    $"Stop the other instance or delete {lockPath} if it is stale.");
            }

            // Dead / stale — clear it.
            TryDelete(lockPath);
        }

        var payload = new LockPayload(
            Pid: Environment.ProcessId,
            StartTime: GetCurrentStartTime(),
            CreatedAt: DateTimeOffset.UtcNow.ToString("O"));

        File.WriteAllText(lockPath, JsonSerializer.Serialize(payload));

        var handle = new ProcessLockFile(lockPath);
        RegisterCleanup(handle);
        return handle;
    }

    public void Release()
    {
        if (released) return;
        released = true;
        // Only remove the file if it still contains our PID (don't clobber a new instance).
        var existing = TryReadPayload(lockPath);
        if (existing?.Pid == Environment.ProcessId)
        {
            TryDelete(lockPath);
        }
    }

    public void Dispose() => Release();

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string ResolveLockPath(string rootPath) =>
        Path.Combine(rootPath, "data", "netbot.pid");

    private record struct LockPayload(int Pid, long? StartTime, string CreatedAt);

    private static LockPayload? TryReadPayload(string lockPath)
    {
        try
        {
            var raw = File.ReadAllText(lockPath);
            var doc = JsonSerializer.Deserialize<JsonElement>(raw);
            var pid = doc.TryGetProperty("Pid", out var pidEl) && pidEl.TryGetInt32(out var p) ? p : (int?)null;
            var startTime = doc.TryGetProperty("StartTime", out var stEl) && stEl.TryGetInt64(out var st) ? st : (long?)null;
            var createdAt = doc.TryGetProperty("CreatedAt", out var ca) ? ca.GetString() : null;
            if (pid is null) return null;
            return new LockPayload(pid.Value, startTime, createdAt ?? string.Empty);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsProcessAlive(int pid, long? expectedStartTime)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (expectedStartTime is not null)
            {
                // On Windows StartTime is available; mismatch = PID was recycled.
                try
                {
                    var actualStart = proc.StartTime.ToFileTimeUtc();
                    return actualStart == expectedStartTime;
                }
                catch
                {
                    // StartTime unavailable (cross-user on Linux without /proc perms) — assume alive.
                    return true;
                }
            }
            return true;
        }
        catch (ArgumentException)
        {
            return false; // No process with that PID.
        }
        catch (InvalidOperationException)
        {
            return false; // Process has already exited.
        }
    }

    private static long? GetCurrentStartTime()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            return proc.StartTime.ToFileTimeUtc();
        }
        catch
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best-effort */ }
    }

    private static void RegisterCleanup(ProcessLockFile handle)
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => handle.Release();
    }
}

public sealed class ProcessLockFileException : Exception
{
    public ProcessLockFileException(string message) : base(message) { }
}
