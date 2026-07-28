namespace netbot.Core.Runtime;

public sealed record RuntimePermissionPolicy(
    bool AllowRead = true,
    bool AllowWrite = true,
    bool AllowShell = true,
    bool AllowUrl = true,
    bool AllowMcp = true,
    bool AllowCustomTools = true)
{
    public bool HasDirectToolSupport => AllowRead || AllowWrite || AllowShell || AllowUrl || AllowMcp || AllowCustomTools;

    public string ToolModeLabel => HasDirectToolSupport ? "direct" : "none";

    public bool Allows(string? permissionKind)
    {
        return RuntimePermissionKinds.Normalize(permissionKind) switch
        {
            RuntimePermissionKinds.Read => AllowRead,
            RuntimePermissionKinds.Write => AllowWrite,
            RuntimePermissionKinds.Shell => AllowShell,
            RuntimePermissionKinds.Url => AllowUrl,
            RuntimePermissionKinds.Mcp => AllowMcp,
            RuntimePermissionKinds.CustomTool => AllowCustomTools,
            _ => false,
        };
    }

    public IReadOnlyList<string> AllowedPermissionKinds()
    {
        var allowed = new List<string>(6);
        if (AllowRead)
        {
            allowed.Add(RuntimePermissionKinds.Read);
        }

        if (AllowWrite)
        {
            allowed.Add(RuntimePermissionKinds.Write);
        }

        if (AllowShell)
        {
            allowed.Add(RuntimePermissionKinds.Shell);
        }

        if (AllowUrl)
        {
            allowed.Add(RuntimePermissionKinds.Url);
        }

        if (AllowMcp)
        {
            allowed.Add(RuntimePermissionKinds.Mcp);
        }

        if (AllowCustomTools)
        {
            allowed.Add(RuntimePermissionKinds.CustomTool);
        }

        return allowed;
    }
}

public sealed record RuntimePermissionPolicyOverrides(
    bool? AllowRead,
    bool? AllowWrite,
    bool? AllowShell,
    bool? AllowUrl,
    bool? AllowMcp,
    bool? AllowCustomTools);

public static class RuntimePermissionKinds
{
    public const string Read = "read";
    public const string Write = "write";
    public const string Shell = "shell";
    public const string Url = "url";
    public const string Mcp = "mcp";
    public const string CustomTool = "custom-tool";

    public static string Normalize(string? permissionKind)
    {
        return (permissionKind ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "read" => Read,
            "write" => Write,
            "shell" => Shell,
            "url" or "web" => Url,
            "mcp" => Mcp,
            "custom-tool" or "custom_tool" or "custom" => CustomTool,
            _ => string.Empty,
        };
    }
}