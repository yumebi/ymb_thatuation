using YmbThatuation.Services;
using Xunit;

namespace YmbThatuation.Tests;

public class CrashRecoveryTests
{
    [Theory]
    [InlineData(false, 1, true)]
    [InlineData(false, 3600, true)]
    [InlineData(true, 1, false)]
    [InlineData(true, 119, false)]
    [InlineData(true, 120, true)]
    public void RestartsUnlessItKeepsCrashing(bool recovered, int seconds, bool expected) =>
        Assert.Equal(expected, CrashRecovery.ShouldRestart(recovered, TimeSpan.FromSeconds(seconds)));
}
