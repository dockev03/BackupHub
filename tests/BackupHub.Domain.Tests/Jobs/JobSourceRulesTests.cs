using BackupHub.Domain.Jobs;

namespace BackupHub.Domain.Tests.Jobs;

public sealed class JobSourceRulesTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("/srv")]
    [InlineData("/srv/data")]
    [InlineData("/srv/my data/2026")]
    [InlineData("/srv/a\\b")]
    public void Linux_CanonicalAbsolutePath_IsAccepted(string path)
    {
        JobSourceRules.TryValidateSource(path, windows: false, out var error).Should().BeTrue(error);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("srv/data")]
    [InlineData("./srv")]
    [InlineData("/srv/")]
    [InlineData("//srv")]
    [InlineData("/srv//data")]
    [InlineData("/srv/./data")]
    [InlineData("/srv/../etc")]
    [InlineData("/srv/..")]
    [InlineData("/srv/da\nta")]
    [InlineData("C:\\Data")]
    public void Linux_NonCanonicalOrRelativePath_IsRefused(string path)
    {
        JobSourceRules.TryValidateSource(path, windows: false, out var error).Should().BeFalse();
        error.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("C:\\")]
    [InlineData("C:\\Data")]
    [InlineData("d:\\Data\\My Photos")]
    [InlineData("D:\\a.b\\c")]
    public void Windows_CanonicalDrivePath_IsAccepted(string path)
    {
        JobSourceRules.TryValidateSource(path, windows: true, out var error).Should().BeTrue(error);
    }

    [Theory]
    [InlineData("C:")]
    [InlineData("C:Data")]
    [InlineData("\\Data")]
    [InlineData("C:/Data")]
    [InlineData("C:\\Data\\")]
    [InlineData("C:\\Data\\\\x")]
    [InlineData("C:\\Data\\..\\Windows")]
    [InlineData("C:\\Data\\.")]
    [InlineData("\\\\server\\share")]
    [InlineData("\\\\?\\C:\\Data")]
    [InlineData("\\\\.\\C:\\Data")]
    [InlineData("C:\\Data\\file.txt:stream")]
    [InlineData("C:\\Data\\name.")]
    [InlineData("C:\\Data\\name ")]
    [InlineData("C:\\Da*ta")]
    [InlineData("C:\\Da?ta")]
    [InlineData("C:\\Da|ta")]
    [InlineData("/srv/data")]
    public void Windows_NonCanonicalOrRemotePath_IsRefused(string path)
    {
        JobSourceRules.TryValidateSource(path, windows: true, out var error).Should().BeFalse();
        error.Should().NotBeEmpty();
    }

    [Fact]
    public void Source_LongerThanTheLimit_IsRefused()
    {
        var path = "/" + new string('a', JobSourceRules.SourceMaxLength);
        JobSourceRules.TryValidateSource(path, windows: false, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("/srv", "/srv", true)]
    [InlineData("/srv/data", "/srv", true)]
    [InlineData("/srv/data/x", "/srv", true)]
    [InlineData("/srv2", "/srv", false)]
    [InlineData("/srvdata", "/srv", false)]
    [InlineData("/sr", "/srv", false)]
    [InlineData("/etc", "/srv", false)]
    [InlineData("/etc/passwd", "/", true)]
    [InlineData("/SRV/data", "/srv", false)]
    public void Linux_RootContainment_IsBySegment_AndCaseSensitive(string source, string root, bool expected)
    {
        JobSourceRules.IsWithinRoots(source, [root], windows: false).Should().Be(expected);
    }

    [Theory]
    [InlineData("C:\\Data", "C:\\Data", true)]
    [InlineData("c:\\data\\x", "C:\\Data", true)]
    [InlineData("C:\\Data2", "C:\\Data", false)]
    [InlineData("D:\\Data", "C:\\Data", false)]
    [InlineData("D:\\x", "D:\\", true)]
    [InlineData("C:\\x", "D:\\", false)]
    public void Windows_RootContainment_IsBySegment_WithoutCase(string source, string root, bool expected)
    {
        JobSourceRules.IsWithinRoots(source, [root], windows: true).Should().Be(expected);
    }

    [Fact]
    public void RootContainment_WithoutRoots_IsRefused()
    {
        JobSourceRules.IsWithinRoots("/srv", [], windows: false).Should().BeFalse();
    }

    [Fact]
    public void RootContainment_TriesEveryRoot()
    {
        JobSourceRules.IsWithinRoots("/home/alice", ["/srv", "/home"], windows: false).Should().BeTrue();
    }

    [Fact]
    public void RootContainment_IgnoresARootWithATrailingSeparator_AsDeclared()
    {
        // Roots are canonical on the agent; a trailing separator other than the volume root is still handled.
        JobSourceRules.IsWithinRoots("/srv/data", ["/srv/"], windows: false).Should().BeTrue();
        JobSourceRules.IsWithinRoots("/srvdata", ["/srv/"], windows: false).Should().BeFalse();
    }

    [Theory]
    [InlineData("*.tmp")]
    [InlineData("/srv/cache")]
    [InlineData("--weird")]
    [InlineData("C:\\Data\\**\\node_modules")]
    public void Exclude_Pattern_IsAccepted(string pattern)
    {
        JobSourceRules.TryValidateExclude(pattern, out var error).Should().BeTrue(error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a\nb")]
    [InlineData("a\0b")]
    public void Exclude_EmptyOrWithControlCharacters_IsRefused(string pattern)
    {
        JobSourceRules.TryValidateExclude(pattern, out _).Should().BeFalse();
    }

    [Fact]
    public void Exclude_LongerThanTheLimit_IsRefused()
    {
        JobSourceRules.TryValidateExclude(new string('a', JobSourceRules.ExcludeMaxLength + 1), out _).Should().BeFalse();
    }
}
