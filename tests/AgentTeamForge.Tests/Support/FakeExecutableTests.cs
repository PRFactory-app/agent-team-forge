namespace AgentTeamForge.Tests.Support;

public sealed class FakeExecutableTests
{
    [Theory]
    [InlineData(20)]
    [InlineData(200_000)] // larger than the pipe buffer
    public void Write_that_fails_names_the_path_and_the_cause(int length)
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var dir = new TempStateDir();
        var path = Path.Combine(dir.Path, "missing", "script");

        var failure = Assert.Throws<InvalidOperationException>(() => FakeExecutable.Write(path, new string('x', length)));

        Assert.Contains(path, failure.Message, StringComparison.Ordinal);
        Assert.Contains("directory", failure.Message, StringComparison.OrdinalIgnoreCase);
    }
}
