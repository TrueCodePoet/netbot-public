using netbot.Core.Workspace;

namespace netbot.Infrastructure.Workspace;

/// <summary>
/// Loads workspace context files from <c>groups/{groupFolder}/</c> inside the netbot
/// root path.  Mirrors OpenClaw's bootstrap-file injection (AGENTS.md, SOUL.md,
/// USER.md, IDENTITY.md, TOOLS.md, BOOTSTRAP.md, HEARTBEAT.md, MEMORY.md, daily
/// memory) plus an optional extra-MD scan so custom workspace files (RULES.md,
/// DECISION_OS.md, PROMPTS.md, etc.) are injected automatically without requiring
/// agent-driven IO tool calls.
/// </summary>
public sealed class WorkspaceContextLoader : IWorkspaceContextLoader
{
    /// <summary>Files injected on every turn (in order).</summary>
    private static readonly string[] CoreFiles =
    [
        "AGENTS.md",
        "SOUL.md",
        "IDENTITY.md",
        "USER.md",
        "TOOLS.md",
    ];

    /// <summary>
    /// Fixed filenames that are handled by dedicated loading sections and must not
    /// be re-injected by the extra-MD scan.
    /// </summary>
    private static readonly HashSet<string> ReservedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "AGENTS.md", "SOUL.md", "IDENTITY.md", "USER.md", "TOOLS.md",
        "BOOTSTRAP.md", "HEARTBEAT.md",
        "MEMORY.md", "memory.md",
    };

    /// <summary>
    /// Files allowed for sub-agent sessions (OpenClaw parity: SUBAGENT_BOOTSTRAP_ALLOWLIST).
    /// Sub-agents only receive operating instructions and tool definitions; soul/
    /// identity/memory are omitted so sub-agents don't confuse themselves with the
    /// parent persona.
    /// </summary>
    private static readonly HashSet<string> SubAgentAllowList = new(StringComparer.OrdinalIgnoreCase)
    {
        "AGENTS.md",
        "TOOLS.md",
    };

    private readonly string rootPath;
    private readonly int maxCharsPerFile;

    /// <param name="rootPath">The netbot data root (NETBOT_DATA_DIR or cwd).</param>
    /// <param name="maxCharsPerFile">
    ///   Per-file truncation limit in characters.
    ///   Matches OpenClaw's <c>agents.defaults.bootstrapMaxChars</c> default of 20 000.
    /// </param>
    /// <param name="scanExtraFiles">
    ///   When <see langword="true"/> (default), all <c>*.md</c> files in the group root
    ///   not already in the fixed bootstrap list are loaded as supplemental context.
    ///   This is netbot's platform-injection equivalent of OpenClaw's agent-driven IO
    ///   tool pattern where BOOTSTRAP.md instructs the agent to <c>read RULES.md</c>,
    ///   <c>read DECISION_OS.md</c>, etc.
    /// </param>
    public WorkspaceContextLoader(string rootPath, int maxCharsPerFile = 20_000, bool scanExtraFiles = true)
    {
        this.rootPath = rootPath;
        this.maxCharsPerFile = maxCharsPerFile;
        ScanExtraFiles = scanExtraFiles;
    }

    /// <summary>
    /// When <see langword="true"/>, extra <c>*.md</c> files in the workspace root are
    /// injected after the fixed bootstrap slots.  Disable for sub-agents or minimal
    /// context modes.
    /// </summary>
    public bool ScanExtraFiles { get; }

    /// <inheritdoc/>
    public async Task<WorkspaceContextResult> LoadAsync(
        string groupFolder,
        bool isScheduledTask = false,
        bool isSubAgent = false,
        CancellationToken cancellationToken = default)
    {
        var workspacePath = Path.Combine(rootPath, "groups", groupFolder);
        if (!Directory.Exists(workspacePath))
        {
            return new WorkspaceContextResult([], HasSoulFile: false, BootstrapConsumed: false);
        }

        var files = new List<WorkspaceFile>();
        var hasSoulFile = false;
        var bootstrapConsumed = false;

        // ── Core files (AGENTS.md, SOUL.md, IDENTITY.md, USER.md, TOOLS.md) ──────
        foreach (var name in CoreFiles)
        {
            // Sub-agents only receive files in their restricted allowlist.
            if (isSubAgent && !SubAgentAllowList.Contains(name))
            {
                continue;
            }

            var filePath = Path.Combine(workspacePath, name);
            if (!File.Exists(filePath))
            {
                continue;
            }

            var (content, truncated) = await ReadTruncatedAsync(filePath, cancellationToken);
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            if (string.Equals(name, "SOUL.md", StringComparison.OrdinalIgnoreCase))
            {
                hasSoulFile = true;
            }

            files.Add(new WorkspaceFile(name, content, truncated));
        }

        // Sub-agents skip all remaining slots (BOOTSTRAP, HEARTBEAT, memory, extras).
        if (!isSubAgent)
        {
            // ── BOOTSTRAP.md — one-time first-run ritual; delete after reading ──────
            var bootstrapPath = Path.Combine(workspacePath, "BOOTSTRAP.md");
            if (File.Exists(bootstrapPath))
            {
                var (content, truncated) = await ReadTruncatedAsync(bootstrapPath, cancellationToken);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    files.Add(new WorkspaceFile("BOOTSTRAP.md", content, truncated));
                    bootstrapConsumed = true;
                }

                // Delete regardless of content so it is truly a one-shot file.
                try { File.Delete(bootstrapPath); } catch (IOException) { }
            }

            // ── HEARTBEAT.md — only included for scheduled (heartbeat) task runs ────
            if (isScheduledTask)
            {
                var heartbeatPath = Path.Combine(workspacePath, "HEARTBEAT.md");
                if (File.Exists(heartbeatPath))
                {
                    var (content, truncated) = await ReadTruncatedAsync(heartbeatPath, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(content))
                    {
                        files.Add(new WorkspaceFile("HEARTBEAT.md", content, truncated));
                    }
                }
            }

            // ── Daily memory: today + yesterday ───────────────────────────────────
            var memoryDir = Path.Combine(workspacePath, "memory");
            if (Directory.Exists(memoryDir))
            {
                var today = DateTimeOffset.UtcNow.Date;
                foreach (var date in new[] { today, today.AddDays(-1) })
                {
                    var memFile = Path.Combine(memoryDir, $"{date:yyyy-MM-dd}.md");
                    if (!File.Exists(memFile))
                    {
                        continue;
                    }

                    var (content, truncated) = await ReadTruncatedAsync(memFile, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(content))
                    {
                        files.Add(new WorkspaceFile($"memory/{date:yyyy-MM-dd}.md", content, truncated));
                    }
                }
            }

            // ── MEMORY.md — durable flat memory file (OpenClaw parity) ───────────
            // OpenClaw loads MEMORY.md as a dedicated bootstrap slot via
            // resolveMemoryBootstrapEntries(), separate from dated daily files.
            // "memory.md" (lowercase) is treated as a fallback alias.
            await TryLoadMemoryFileAsync(workspacePath, files, cancellationToken);

            // ── Extra .md files — supplemental workspace context ──────────────────
            // Loads RULES.md, DECISION_OS.md, PROMPTS.md, SOURCES.md, etc.
            // This is netbot's equivalent of OpenClaw's agent-driven IO tool pattern
            // where BOOTSTRAP.md instructs the agent to read additional workspace files.
            if (ScanExtraFiles)
            {
                var alreadyLoaded = new HashSet<string>(files.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
                var extras = Directory
                    .GetFiles(workspacePath, "*.md", SearchOption.TopDirectoryOnly)
                    .Select(Path.GetFileName)
                    .OfType<string>()
                    .Where(n => !n.StartsWith('.') && !ReservedFileNames.Contains(n) && !alreadyLoaded.Contains(n))
                    .Order(StringComparer.OrdinalIgnoreCase);

                foreach (var extraName in extras)
                {
                    var filePath = Path.Combine(workspacePath, extraName);
                    var (content, truncated) = await ReadTruncatedAsync(filePath, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(content))
                    {
                        files.Add(new WorkspaceFile(extraName, content, truncated));
                    }
                }
            }
        }

        return new WorkspaceContextResult(files, hasSoulFile, bootstrapConsumed);
    }

    /// <summary>
    /// Loads MEMORY.md (or memory.md as a case-insensitive fallback) as a durable flat
    /// memory slot, mirroring OpenClaw's resolveMemoryBootstrapEntries() which loads the
    /// flat MEMORY.md alongside the dated daily memory files.
    /// </summary>
    private async Task TryLoadMemoryFileAsync(
        string workspacePath,
        List<WorkspaceFile> files,
        CancellationToken cancellationToken)
    {
        // Prefer exact MEMORY.md; fall back to memory.md (case-insensitive variant).
        var candidates = new[] { "MEMORY.md", "memory.md" };
        foreach (var candidate in candidates)
        {
            var path = Path.Combine(workspacePath, candidate);
            if (!File.Exists(path))
            {
                continue;
            }

            // Avoid double-loading if MEMORY.md and memory.md resolve to the same file
            // (e.g. on case-insensitive file systems).
            if (files.Any(f => string.Equals(f.Name, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                break;
            }

            var (content, truncated) = await ReadTruncatedAsync(path, cancellationToken);
            if (!string.IsNullOrWhiteSpace(content))
            {
                files.Add(new WorkspaceFile(candidate, content, truncated));
            }

            // Found and loaded; don't also load the lowercase alias on the same FS.
            break;
        }
    }

    private async Task<(string Content, bool Truncated)> ReadTruncatedAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var raw = await File.ReadAllTextAsync(path, cancellationToken);
        var trimmed = raw.Trim();

        if (trimmed.Length <= maxCharsPerFile)
        {
            return (trimmed, false);
        }

        return (trimmed[..maxCharsPerFile] + "\n\n[... truncated ...]", true);
    }
}
