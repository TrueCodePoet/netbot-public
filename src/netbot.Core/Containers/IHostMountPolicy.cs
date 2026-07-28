namespace netbot.Core.Containers;

public interface IHostMountPolicy
{
    string AllowlistPath { get; }
    bool IsAllowed(string hostPath);
}
