using System.Text.Json;
using netbot.Core.Ipc;

namespace netbot.Infrastructure.Ipc;

public sealed class IpcWatcher : IIpcWatcher
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly string ipcBaseDir;
    private readonly IIpcProcessor processor;
    private readonly string mainGroupFolder;

    public IpcWatcher(string rootPath, IIpcProcessor processor, string mainGroupFolder = "main")
    {
        ipcBaseDir = Path.Combine(rootPath, "data", "ipc");
        this.processor = processor;
        this.mainGroupFolder = mainGroupFolder;
        Directory.CreateDirectory(ipcBaseDir);
    }

    public async Task ProcessPendingAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(ipcBaseDir))
        {
            return;
        }

        foreach (var groupDir in Directory.EnumerateDirectories(ipcBaseDir))
        {
            var sourceGroup = Path.GetFileName(groupDir);
            if (string.Equals(sourceGroup, "errors", StringComparison.Ordinal))
            {
                continue;
            }

            var isMain = string.Equals(sourceGroup, mainGroupFolder, StringComparison.Ordinal);
            await ProcessFolderAsync(Path.Combine(groupDir, "messages"), sourceGroup, isMain, ProcessMessageFileAsync, cancellationToken);
            await ProcessFolderAsync(Path.Combine(groupDir, "tasks"), sourceGroup, isMain, ProcessTaskFileAsync, cancellationToken);
        }
    }

    private async Task ProcessFolderAsync(
        string folder,
        string sourceGroup,
        bool isMain,
        Func<string, string, bool, CancellationToken, Task> handler,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var filePath in Directory.EnumerateFiles(folder, "*.json"))
        {
            var fileName = Path.GetFileName(filePath);
            try
            {
                await handler(filePath, sourceGroup, isMain, cancellationToken);
                File.Delete(filePath);
            }
            catch
            {
                Quarantine(filePath, sourceGroup, fileName);
            }
        }
    }

    private async Task ProcessMessageFileAsync(string filePath, string sourceGroup, bool isMain, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(filePath);
        var request = await JsonSerializer.DeserializeAsync<IpcMessageRequest>(stream, SerializerOptions, cancellationToken);
        if (request is null)
        {
            throw new InvalidOperationException("Invalid IPC message payload.");
        }

        await processor.ProcessMessageAsync(request, sourceGroup, isMain, cancellationToken);
    }

    private async Task ProcessTaskFileAsync(string filePath, string sourceGroup, bool isMain, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(filePath);
        var request = await JsonSerializer.DeserializeAsync<IpcTaskRequest>(stream, SerializerOptions, cancellationToken);
        if (request is null)
        {
            throw new InvalidOperationException("Invalid IPC task payload.");
        }

        await processor.ProcessTaskAsync(request, sourceGroup, isMain, cancellationToken);
    }

    private void Quarantine(string originalPath, string sourceGroup, string fileName)
    {
        var errorsDir = Path.Combine(ipcBaseDir, "errors");
        Directory.CreateDirectory(errorsDir);
        var targetPath = Path.Combine(errorsDir, $"{sourceGroup}-{fileName}");

        if (File.Exists(targetPath))
        {
            File.Delete(targetPath);
        }

        File.Move(originalPath, targetPath);
    }
}
