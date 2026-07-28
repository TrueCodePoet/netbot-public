namespace netbot.Core.Containers;

public interface IContainerProcessObserver
{
    void OnProcessStarted(string executable, int processId, IReadOnlyList<string> arguments);
    void OnProcessExited(int processId, int exitCode, bool timedOut);
}
