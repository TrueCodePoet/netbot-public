namespace netbot.Core.Hosting;

public sealed record RuntimeFoldersOptions(
    string RootPath,
    string MainGroupFolder = "main"
);