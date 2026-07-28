namespace netbot.Core.Workspace;

/// <summary>
/// Loads workspace context files (AGENTS.md, SOUL.md, USER.md, etc.) for a given group
/// and returns them ready for injection into the agent prompt — matching OpenClaw's
/// bootstrap-file injection convention.
/// </summary>
public interface IWorkspaceContextLoader
{
    /// <summary>
    /// Load workspace context for <paramref name="groupFolder"/>.
    /// </summary>
    /// <param name="groupFolder">The group folder name (e.g. "main", "work").</param>
    /// <param name="isScheduledTask">
    ///   When true, HEARTBEAT.md is included (matching OpenClaw heartbeat-run behaviour).
    /// </param>
    /// <param name="isSubAgent">
    ///   When true, only AGENTS.md and TOOLS.md are returned (OpenClaw
    ///   SUBAGENT_BOOTSTRAP_ALLOWLIST parity).  SOUL, IDENTITY, USER, memory, extra
    ///   files, and one-shot files are omitted so sub-agents do not inherit the parent
    ///   persona or private memory.
    /// </param>
    Task<WorkspaceContextResult> LoadAsync(
        string groupFolder,
        bool isScheduledTask = false,
        bool isSubAgent = false,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Result returned by <see cref="IWorkspaceContextLoader.LoadAsync"/>.
/// </summary>
public sealed record WorkspaceContextResult(
    IReadOnlyList<WorkspaceFile> Files,
    bool HasSoulFile,
    bool BootstrapConsumed)
{
    /// <summary>True when no context files were found for the group.</summary>
    public bool IsEmpty => Files.Count == 0;
}

/// <summary>A single workspace file that was loaded and is ready to inject.</summary>
public sealed record WorkspaceFile(
    /// <summary>Relative file name, e.g. "AGENTS.md" or "memory/2026-02-19.md".</summary>
    string Name,
    /// <summary>File content — possibly truncated at the configured character limit.</summary>
    string Content,
    /// <summary>True when the content was truncated to the character limit.</summary>
    bool Truncated);
