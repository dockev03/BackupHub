using System.Diagnostics;
using BackupHub.Agent.Browsing;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Browsing;

/// <summary>Phase 03, sub-step 03a: every way out of the roots is refused (SECURITY.md S4), on Linux and Windows.</summary>
public sealed class PathGuardTests : IDisposable
{
    private readonly BrowsingTree _tree = new();

    public void Dispose() => _tree.Dispose();

    private static char Sep => Path.DirectorySeparatorChar;

    private ResponseStatus StatusOf(string path, PathGuard? guard = null)
    {
        var act = () => (guard ?? _tree.Guard()).Resolve(path);
        return act.Should().Throw<BrowsingException>().Which.Status;
    }

    [Fact]
    public void TheRootItself_IsAccepted()
    {
        var resolved = _tree.Guard().Resolve(_tree.Root);

        resolved.Path.Should().Be(_tree.Root);
        Directory.Exists(resolved.RealPath).Should().BeTrue();
    }

    [Fact]
    public void TheRootWithATrailingSeparator_IsAccepted()
    {
        _tree.Guard().Resolve(_tree.Root + Sep).Path.Should().Be(_tree.Root + Sep);
    }

    [Fact]
    public void ADirectoryBelowTheRoot_IsAccepted()
    {
        var sub = _tree.Dir("root", "a", "b");

        _tree.Guard().Resolve(sub).Path.Should().Be(sub);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("a/..")]
    [InlineData("a/../..")]
    [InlineData("../outside")]
    [InlineData("a/../../outside")]
    [InlineData(".")]
    [InlineData("./a")]
    [InlineData("a/.")]
    public void DotSegments_AreRefused(string relative)
    {
        _tree.Dir("root", "a");
        var path = _tree.Root + Sep + relative.Replace('/', Sep);

        StatusOf(path).Should().Be(ResponseStatus.ErrorInvalid);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("C")]
    [InlineData("C:")]
    [InlineData("root")]
    [InlineData("./root")]
    [InlineData("../root")]
    public void RelativePaths_AreRefused(string path)
    {
        StatusOf(path).Should().Be(ResponseStatus.ErrorInvalid);
    }

    [Fact]
    public void DoubledSeparators_AreRefused()
    {
        _tree.Dir("root", "a");

        StatusOf(_tree.Root + Sep + Sep + "a").Should().Be(ResponseStatus.ErrorInvalid);
    }

    [Fact]
    public void ANulCharacter_IsRefused()
    {
        StatusOf(_tree.Root + Sep + "a\0b").Should().Be(ResponseStatus.ErrorInvalid);
    }

    [Fact]
    public void ATooLongPath_IsRefused()
    {
        StatusOf(_tree.Root + Sep + new string('a', PathGuard.MaxPathLength)).Should().Be(ResponseStatus.ErrorInvalid);
    }

    [Fact]
    public void TheParentOfTheRoot_IsRefused()
    {
        StatusOf(_tree.Base).Should().Be(ResponseStatus.ErrorForbiddenPath);
        StatusOf(_tree.Outside).Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Fact]
    public void ASiblingSharingThePrefixOfTheRoot_IsRefused()
    {
        StatusOf(_tree.PrefixSibling).Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Fact]
    public void AMissingDirectory_IsNotFound()
    {
        StatusOf(Path.Join(_tree.Root, "missing")).Should().Be(ResponseStatus.ErrorNotFound);
    }

    [Fact]
    public void AFile_IsNotADirectory()
    {
        var file = _tree.FileAt("x", "root", "file.txt");

        StatusOf(file).Should().Be(ResponseStatus.ErrorInvalid);
    }

    [Fact]
    public void ASymbolicLinkStayingInTheRoot_IsFollowed()
    {
        var target = _tree.Dir("root", "real");
        var link = Path.Join(_tree.Root, "link");
        Directory.CreateSymbolicLink(link, target);

        var resolved = _tree.Guard().Resolve(link);

        resolved.Path.Should().Be(link);
        PathGuard.IsSameOrUnder(resolved.RealPath, NativeRealPath(_tree.Root)).Should().BeTrue();
    }

    [Fact]
    public void ASymbolicLinkLeavingTheRoot_IsRefused()
    {
        var link = Path.Join(_tree.Root, "escape");
        Directory.CreateSymbolicLink(link, _tree.Outside);

        StatusOf(link).Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Fact]
    public void ARelativeSymbolicLinkLeavingTheRoot_IsRefused()
    {
        var link = Path.Join(_tree.Root, "escape");
        Directory.CreateSymbolicLink(link, Path.Join("..", "outside"));

        StatusOf(link).Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Fact]
    public void AChainOfLinksLeavingTheRoot_IsRefused()
    {
        var second = Path.Join(_tree.Root, "second");
        Directory.CreateSymbolicLink(second, _tree.Outside);
        var first = Path.Join(_tree.Root, "first");
        Directory.CreateSymbolicLink(first, second);

        StatusOf(first).Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Fact]
    public void ADirectoryReachedThroughALinkLeavingTheRoot_IsRefused()
    {
        _tree.Dir("outside", "deeper");
        Directory.CreateSymbolicLink(Path.Join(_tree.Root, "escape"), _tree.Outside);

        StatusOf(Path.Join(_tree.Root, "escape", "deeper")).Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Fact]
    public void ALoopOfLinks_IsRefused()
    {
        var a = Path.Join(_tree.Root, "a");
        var b = Path.Join(_tree.Root, "b");
        Directory.CreateSymbolicLink(a, b);
        Directory.CreateSymbolicLink(b, a);

        StatusOf(a).Should().BeOneOf(ResponseStatus.ErrorForbiddenPath, ResponseStatus.ErrorNotFound);
    }

    [Fact]
    public void ARootThatIsItselfALink_IsListed()
    {
        var target = _tree.Dir("elsewhere", "data");
        var linkedRoot = Path.Join(_tree.Base, "linked-root");
        Directory.CreateSymbolicLink(linkedRoot, target);
        _tree.Dir("elsewhere", "data", "sub");
        var guard = new PathGuard([linkedRoot], new BrowsingExclusions([]));

        guard.Resolve(linkedRoot).Path.Should().Be(linkedRoot);
        guard.Resolve(Path.Join(linkedRoot, "sub")).Path.Should().Be(Path.Join(linkedRoot, "sub"));
    }

    [Fact]
    public void AnExcludedDirectory_IsRefused_AndEverythingBelowIt()
    {
        var secret = _tree.Dir("root", "secret", "child");
        var guard = _tree.Guard(Path.Join(_tree.Root, "secret"));

        StatusOf(Path.Join(_tree.Root, "secret"), guard).Should().Be(ResponseStatus.ErrorForbiddenPath);
        StatusOf(secret, guard).Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Fact]
    public void AnExcludedDirectory_ReachedThroughALink_IsRefused()
    {
        var secret = _tree.Dir("root", "secret");
        var link = Path.Join(_tree.Root, "innocent");
        Directory.CreateSymbolicLink(link, secret);
        var guard = new PathGuard([_tree.Root], new BrowsingExclusions([NativeRealPath(secret)]));

        StatusOf(link, guard).Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Fact]
    public void AnExcludedPattern_WithAWildcardSegment_IsRefused()
    {
        var keys = _tree.Dir("root", "bob", ".ssh");
        var guard = _tree.Guard(Path.Join(_tree.Root, "*", ".ssh"));

        StatusOf(keys, guard).Should().Be(ResponseStatus.ErrorForbiddenPath);
        guard.Resolve(_tree.Dir("root", "bob", "docs")).Should().NotBeNull();
    }

    [Fact]
    public void AnExcludedPath_IsRefusedBeforeLookingAtTheDisk()
    {
        // Same answer whether it exists or not: the exclusion reveals nothing.
        var guard = _tree.Guard(Path.Join(_tree.Root, "secret"));

        StatusOf(Path.Join(_tree.Root, "secret", "missing"), guard).Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Theory]
    [InlineData("caf\u00e9")]
    [InlineData("cafe\u0301")]
    [InlineData("\U0001F4C1 docs")]
    [InlineData("日本語")]
    public void UnicodeNames_AreAccepted(string name)
    {
        var dir = _tree.Dir("root", name);

        _tree.Guard().Resolve(dir).Path.Should().Be(dir);
    }

    [Fact]
    public void LinuxPaths_AreCaseSensitive()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Linux only.");
        _tree.Dir("root", "Data");

        StatusOf(_tree.Root.ToUpperInvariant()).Should().Be(ResponseStatus.ErrorForbiddenPath);
        StatusOf(Path.Join(_tree.Root, "data")).Should().Be(ResponseStatus.ErrorNotFound);
    }

    [Fact]
    public void LinuxBackslashes_AreOrdinaryCharacters()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Linux only.");
        var dir = _tree.Dir("root", @"a\..\..");

        _tree.Guard().Resolve(dir).Path.Should().Be(dir);
    }

    [Theory]
    [InlineData(@"\\server\share")]
    [InlineData(@"\\server\share\root")]
    [InlineData(@"//server/share")]
    [InlineData(@"\\?\C:\")]
    [InlineData(@"\\.\C:\")]
    [InlineData(@"\\?\UNC\server\share")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"C:")]
    [InlineData(@"C:dir")]
    [InlineData(@"\Windows")]
    [InlineData(@"C:/Windows")]
    public void WindowsUncDeviceAndDriveRelativePaths_AreRefused(string path)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");

        StatusOf(path).Should().Be(ResponseStatus.ErrorInvalid);
    }

    [Theory]
    [InlineData("file.txt:stream")]
    [InlineData("dir::$INDEX_ALLOCATION")]
    [InlineData("dir.")]
    [InlineData("dir ")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("COM1")]
    [InlineData("a*")]
    [InlineData("a?")]
    public void WindowsAliasingNames_AreRefused(string name)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        _tree.Dir("root", "dir");

        StatusOf(_tree.Root + Sep + name).Should().Be(ResponseStatus.ErrorInvalid);
    }

    [Fact]
    public void WindowsPaths_IgnoreCase()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        var dir = _tree.Dir("root", "Data");
        var other = dir.ToUpperInvariant();

        _tree.Guard().Resolve(other).Path.Should().Be(other);
    }

    [Fact]
    public void WindowsExclusions_IgnoreCase()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        var secret = _tree.Dir("root", "Secret");
        var guard = _tree.Guard(secret);

        StatusOf(secret.ToUpperInvariant(), guard).Should().Be(ResponseStatus.ErrorForbiddenPath);
        StatusOf(secret.ToLowerInvariant(), guard).Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Fact]
    public void WindowsAnotherDrive_IsRefused()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        var drive = Path.GetPathRoot(_tree.Root)!;
        var other = string.Equals(drive, @"C:\", StringComparison.OrdinalIgnoreCase) ? @"D:\" : @"C:\";

        StatusOf(other + _tree.Root[3..]).Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Fact]
    public void WindowsJunctionStayingInTheRoot_IsFollowed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        var target = _tree.Dir("root", "real");
        var junction = Path.Join(_tree.Root, "junction");
        BrowsingTree.Junction(junction, target);

        _tree.Guard().Resolve(junction).Path.Should().Be(junction);
    }

    [Fact]
    public void WindowsJunctionLeavingTheRoot_IsRefused()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        var junction = Path.Join(_tree.Root, "junction");
        BrowsingTree.Junction(junction, _tree.Outside);

        StatusOf(junction).Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Fact]
    public void WindowsShortName_OfAnExcludedDirectory_IsRefused()
    {
        // GetFullPath expands 8.3 names: a short name is not canonical and is refused before any lookup; the resolved
        // path would be caught by the exclusions anyway.
        WindowsShortName_IsRefused(excluded: true);
    }

    [Fact]
    public void WindowsShortName_OfAnAllowedDirectory_IsRefusedAsNotCanonical()
    {
        WindowsShortName_IsRefused(excluded: false);
    }

    private void WindowsShortName_IsRefused(bool excluded)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        var secret = _tree.Dir("root", "averylongsecretdirectory");
        var shortName = ShortPath(secret);
        Assert.SkipWhen(string.Equals(shortName, secret, StringComparison.OrdinalIgnoreCase), "8.3 names are disabled on this volume.");
        var guard = excluded ? _tree.Guard(NativeRealPath(secret)) : _tree.Guard();

        StatusOf(shortName, guard).Should().BeOneOf(ResponseStatus.ErrorInvalid, ResponseStatus.ErrorForbiddenPath);
    }

    [Fact]
    public void DefaultExclusions_CoverTheSecretsOfTheSystemAndTheAgentData()
    {
        var data = OperatingSystem.IsWindows() ? @"C:\ProgramData\Agent" : "/var/lib/agent";
        var exclusions = BrowsingExclusions.Default(data);

        exclusions.IsExcluded(Path.Join(data, "identity")).Should().BeTrue();
        if (OperatingSystem.IsWindows())
        {
            exclusions.IsExcluded(Path.Join(Environment.SystemDirectory, "config", "SAM")).Should().BeTrue();
            exclusions.IsExcluded(Path.Join(Environment.SystemDirectory, "CONFIG").ToUpperInvariant()).Should().BeTrue();
            exclusions.IsExcluded(@"C:\Users\bob\.ssh").Should().BeTrue();
            exclusions.IsExcluded(Environment.SystemDirectory).Should().BeFalse();
            exclusions.IsExcluded(@"C:\Users\bob\Documents").Should().BeFalse();
        }
        else
        {
            exclusions.IsExcluded("/etc/shadow").Should().BeTrue();
            exclusions.IsExcluded("/etc/gshadow").Should().BeTrue();
            exclusions.IsExcluded("/etc/ssh/ssh_host_ed25519_key").Should().BeTrue();
            exclusions.IsExcluded("/root/.ssh").Should().BeTrue();
            exclusions.IsExcluded("/root/.ssh/id_ed25519").Should().BeTrue();
            exclusions.IsExcluded("/home/bob/.ssh/authorized_keys").Should().BeTrue();
            exclusions.IsExcluded("/etc/passwd").Should().BeFalse();
            exclusions.IsExcluded("/etc/ssh/sshd_config").Should().BeFalse();
            exclusions.IsExcluded("/home/bob/docs").Should().BeFalse();
            exclusions.IsExcluded("/etc/shadowx").Should().BeFalse();
        }
    }

    [Fact]
    public void DefaultExclusions_ApplyEvenWhenTheWholeDiskIsARoot()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Linux paths.");
        var guard = new PathGuard(["/"], BrowsingExclusions.Default("/var/lib/agent"));

        StatusOf("/root/.ssh", guard).Should().Be(ResponseStatus.ErrorForbiddenPath);
        StatusOf("/var/lib/agent", guard).Should().Be(ResponseStatus.ErrorForbiddenPath);
        StatusOf("/etc/ssh/ssh_host_rsa_key", guard).Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Theory]
    [InlineData(@"\\?\C:\data", @"C:\data")]
    [InlineData(@"\\?\D:\", @"D:\")]
    public void FinalWindowsPaths_LoseTheirPrefix(string final, string expected)
    {
        NativePaths.FromFinalPath(final).Should().Be(expected);
    }

    [Theory]
    [InlineData(@"\\?\UNC\server\share")]
    [InlineData(@"\\?\Volume{12345678-1234-1234-1234-123456789012}\data")]
    [InlineData(@"C:\data")]
    public void FinalWindowsPaths_OutsideLocalDrives_AreRefused(string final)
    {
        var act = () => NativePaths.FromFinalPath(final);

        act.Should().Throw<BrowsingException>().Which.Status.Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Theory]
    [InlineData("/data", "/data", true)]
    [InlineData("/data/sub", "/data", true)]
    [InlineData("/data/", "/data", true)]
    [InlineData("/data2", "/data", false)]
    [InlineData("/dat", "/data", false)]
    [InlineData("/data/sub", "/", true)]
    public void IsSameOrUnder_RespectsSegmentBoundaries(string path, string root, bool expected)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Linux paths.");

        PathGuard.IsSameOrUnder(path, root).Should().Be(expected);
    }

    private static string NativeRealPath(string path) => NativePaths.Resolve(path);

    /// <summary>The 8.3 name, as the shell prints it; the long path when the volume has none.</summary>
    private static string ShortPath(string path)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c for %I in (\"{path}\") do @echo %~sI")
        {
            RedirectStandardOutput = true,
        })!;
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return output.Length == 0 ? path : output;
    }
}
