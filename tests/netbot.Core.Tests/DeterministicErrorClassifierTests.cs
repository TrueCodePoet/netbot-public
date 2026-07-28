using netbot.Core.Errors;

namespace netbot.Core.Tests;

public sealed class DeterministicErrorClassifierTests
{
    [Theory]
    [InlineData(typeof(TimeoutException), NetbotErrorCode.Timeout)]
    [InlineData(typeof(OperationCanceledException), NetbotErrorCode.Timeout)]
    [InlineData(typeof(UnauthorizedAccessException), NetbotErrorCode.Unauthorized)]
    [InlineData(typeof(ArgumentException), NetbotErrorCode.InvalidRequest)]
    [InlineData(typeof(InvalidOperationException), NetbotErrorCode.RuntimeUnavailable)]
    [InlineData(typeof(HttpRequestException), NetbotErrorCode.DependencyFailure)]
    public void Classify_MapsCommonExceptionsDeterministically(Type exceptionType, NetbotErrorCode expected)
    {
        var exception = (Exception)Activator.CreateInstance(exceptionType, "boom")!;
        var actual = DeterministicErrorClassifier.Classify(exception);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Classify_UsesNetbotExceptionCode_WhenAvailable()
    {
        var actual = DeterministicErrorClassifier.Classify(new NetbotException(NetbotErrorCode.PolicyViolation, "blocked"));
        Assert.Equal(NetbotErrorCode.PolicyViolation, actual);
    }
}
