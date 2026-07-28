using netbot.Infrastructure.Containers;

namespace netbot.Infrastructure.Tests;

public sealed class ContainerOutputParserTests
{
    [Fact]
    public void ParseLines_ParsesJsonEvents()
    {
        var parser = new ContainerOutputParser();
        var events = parser.ParseLines(new[]
        {
            "{\"type\":\"result\",\"text\":\"done\",\"sessionId\":\"s1\"}"
        });

        Assert.Single(events);
        Assert.Equal("result", events[0].Type);
        Assert.Equal("done", events[0].Text);
        Assert.Equal("s1", events[0].SessionId);
    }

    [Fact]
    public void ParseLines_FallsBackToTextEvents()
    {
        var parser = new ContainerOutputParser();
        var events = parser.ParseLines(new[]
        {
            "plain text line"
        });

        Assert.Single(events);
        Assert.Equal("text", events[0].Type);
        Assert.Equal("plain text line", events[0].Text);
    }
}
