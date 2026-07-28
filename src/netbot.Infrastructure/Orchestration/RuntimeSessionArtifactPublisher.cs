using netbot.Core.Channels;
using netbot.Core.Observability;

namespace netbot.Infrastructure.Orchestration;

internal sealed class RuntimeSessionArtifactPublisher(string rootPath)
{
    private static readonly ChannelFallbackPolicy DefaultFallbackPolicy = new(
        AllowExternalUrl: false,
        AllowTextOnly: true,
        TextTemplate: "Generated file: {name}");

    private readonly string rootPath = string.IsNullOrWhiteSpace(rootPath)
        ? Directory.GetCurrentDirectory()
        : rootPath;

    public RuntimeArtifactSnapshot CaptureSnapshot(string groupFolder)
    {
        var sessionRoot = GetSessionRoot(groupFolder);
        if (!Directory.Exists(sessionRoot))
        {
            return new RuntimeArtifactSnapshot(new Dictionary<string, RuntimeArtifactStamp>(StringComparer.OrdinalIgnoreCase));
        }

        var files = EnumeratePublishableFiles(sessionRoot)
            .Select(filePath => CreateArtifactEntry(sessionRoot, filePath))
            .ToDictionary(entry => entry.RelativePath, entry => entry.Stamp, StringComparer.OrdinalIgnoreCase);

        return new RuntimeArtifactSnapshot(files);
    }

    public async Task<RuntimeArtifactPublishResult> PublishNewArtifactsAsync(
        IChannel channel,
        string groupFolder,
        string chatJid,
        RuntimeArtifactSnapshot before,
        string? caption,
        CancellationToken cancellationToken)
    {
        if (channel is not IAssetAwareChannel assetAwareChannel)
        {
            return RuntimeArtifactPublishResult.None;
        }

        var sessionRoot = GetSessionRoot(groupFolder);
        if (!Directory.Exists(sessionRoot))
        {
            return RuntimeArtifactPublishResult.None;
        }

        var currentFiles = EnumeratePublishableFiles(sessionRoot)
            .Select(filePath => CreateArtifactEntry(sessionRoot, filePath))
            .Where(entry => !before.Files.TryGetValue(entry.RelativePath, out var previous) || previous != entry.Stamp)
            .OrderBy(entry => entry.Stamp.LastWriteUtcTicks)
            .ThenBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (currentFiles.Length == 0)
        {
            return RuntimeArtifactPublishResult.None;
        }

        var publishedCount = 0;
        var captionConsumed = false;

        foreach (var artifact in currentFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var outboundAsset = CreateOutboundAsset(artifact.FilePath);
                var assetCaption = !captionConsumed && !string.IsNullOrWhiteSpace(caption)
                    ? caption
                    : null;

                await assetAwareChannel.PublishAssetAsync(
                    chatJid,
                    outboundAsset,
                    assetCaption,
                    DefaultFallbackPolicy,
                    cancellationToken).ConfigureAwait(false);

                publishedCount++;
                captionConsumed |= !string.IsNullOrWhiteSpace(assetCaption);
            }
            catch (Exception ex)
            {
                NetbotLog.Info("runtime.artifact.publish.failed", new Dictionary<string, object?>
                {
                    ["groupFolder"] = groupFolder,
                    ["chatJid"] = chatJid,
                    ["file"] = artifact.RelativePath,
                    ["error"] = ex.Message
                });
            }
        }

        return publishedCount == 0
            ? RuntimeArtifactPublishResult.None
            : new RuntimeArtifactPublishResult(publishedCount, captionConsumed);
    }

    private string GetSessionRoot(string groupFolder)
        => Path.Combine(rootPath, "data", "sessions", groupFolder);

    private static RuntimeArtifactEntry CreateArtifactEntry(string sessionRoot, string filePath)
    {
        var fileInfo = new FileInfo(filePath);
        var relativePath = Path.GetRelativePath(sessionRoot, filePath).Replace('\\', '/');
        return new RuntimeArtifactEntry(
            filePath,
            relativePath,
            new RuntimeArtifactStamp(fileInfo.Length, fileInfo.LastWriteTimeUtc.Ticks));
    }

    private static IEnumerable<string> EnumeratePublishableFiles(string sessionRoot)
    {
        foreach (var filePath in Directory.EnumerateFiles(sessionRoot, "*", SearchOption.AllDirectories))
        {
            if (IsPublishableFile(sessionRoot, filePath))
            {
                yield return filePath;
            }
        }
    }

    private static bool IsPublishableFile(string sessionRoot, string filePath)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists || fileInfo.Length <= 0)
        {
            return false;
        }

        var relativePath = Path.GetRelativePath(sessionRoot, filePath).Replace('\\', '/');
        var fileName = Path.GetFileName(relativePath);
        if (fileName.Equals("bridge-session.json", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("events.jsonl", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("workspace.yaml", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("workspace.yml", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("index.md", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Any(segment => segment.Equals("checkpoints", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("research", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (relativePath.Contains("/files/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return GuessAssetKind(filePath) is not null;
    }

    private static ChannelOutboundAsset CreateOutboundAsset(string filePath)
    {
        var kind = GuessAssetKind(filePath) ?? "file";
        var fileName = Path.GetFileName(filePath);

        return new ChannelOutboundAsset(
            Kind: kind,
            SourcePath: filePath,
            FileName: fileName,
            ContentType: GuessContentType(filePath),
            PreviewText: $"Generated {kind}: {fileName}");
    }

    private static string? GuessAssetKind(string filePath)
    {
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        return extension switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" => "image",
            ".mp3" or ".wav" or ".ogg" or ".m4a" or ".flac" => "audio",
            ".mp4" or ".mov" or ".avi" or ".mkv" or ".webm" => "video",
            ".pdf" or ".txt" or ".csv" or ".zip" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" => "file",
            _ => null
        };
    }

    private static string? GuessContentType(string filePath)
    {
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        return extension switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".svg" => "image/svg+xml",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            ".m4a" => "audio/mp4",
            ".flac" => "audio/flac",
            ".mp4" => "video/mp4",
            ".mov" => "video/quicktime",
            ".avi" => "video/x-msvideo",
            ".mkv" => "video/x-matroska",
            ".webm" => "video/webm",
            ".pdf" => "application/pdf",
            ".txt" => "text/plain",
            ".csv" => "text/csv",
            ".zip" => "application/zip",
            ".doc" => "application/msword",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xls" => "application/vnd.ms-excel",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".ppt" => "application/vnd.ms-powerpoint",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            _ => "application/octet-stream"
        };
    }

    internal sealed record RuntimeArtifactSnapshot(IReadOnlyDictionary<string, RuntimeArtifactStamp> Files);

    internal sealed record RuntimeArtifactPublishResult(int PublishedCount, bool ConsumedCaption)
    {
        public static RuntimeArtifactPublishResult None { get; } = new(0, false);
    }

    internal sealed record RuntimeArtifactStamp(long SizeBytes, long LastWriteUtcTicks);

    private sealed record RuntimeArtifactEntry(string FilePath, string RelativePath, RuntimeArtifactStamp Stamp);
}