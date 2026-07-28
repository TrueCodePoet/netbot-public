using netbot.Core.Runtime;

namespace netbot.Core.Tests;

public sealed class RuntimeContractsTests
{
    [Fact]
    public void AgentRunRequest_PreservesExpectedFields()
    {
        var request = new AgentRunRequest(
            GroupFolder: "main",
            ChatJid: "123@s.whatsapp.net",
            Prompt: "hello",
            SessionId: "sess-1",
            IsScheduledTask: true);

        Assert.Equal("main", request.GroupFolder);
        Assert.Equal("123@s.whatsapp.net", request.ChatJid);
        Assert.Equal("hello", request.Prompt);
        Assert.Equal("sess-1", request.SessionId);
        Assert.True(request.IsScheduledTask);
    }
}