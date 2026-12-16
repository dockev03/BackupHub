using System.Reflection;
using System.Text.Json;
using BackupHub.Agent.Enrollment;
using BackupHub.Agent.Tests.Updates;
using BackupHub.Agent.Updates;

namespace BackupHub.Agent.Tests.Distribution;

/// <summary>W04: the agent takes its names from <c>branding/&lt;brand&gt;/agent-brand.json</c> and refuses a hostile one.</summary>
[Collection("Distribution")]
public sealed class AgentBrandTests : IDisposable
{
    private static readonly string[] UpdateKeyFields = ["updatePublicKey", "updatePublicKeyNext"];

    private static readonly string[] IdentityFields =
    [
        "serviceName", "binaryName", "linuxInstallDir", "linuxConfigDir", "linuxDataDir", "windowsCompany", "windowsProductName", "msiUpgradeCode",
    ];

    private readonly string _work = DistributionTools.NewTempDirectory();

    [Fact]
    public void DefaultBrand_NamesTheBuiltAgent()
    {
        var assembly = typeof(AgentInfoFactory).Assembly;

        assembly.GetName().Name.Should().Be("backuphub-agent");
        assembly.GetCustomAttribute<AssemblyCompanyAttribute>()!.Company.Should().Be("BackupHub");
        assembly.GetCustomAttribute<AssemblyProductAttribute>()!.Product.Should().Be("BackupHub Agent");
        assembly.GetCustomAttribute<AssemblyTitleAttribute>()!.Title.Should().Be("BackupHub Agent");
    }

    [Fact]
    public void TestBrand_NamesTheAgentBinaryAndItsVersionResources()
    {
        var brand = DistributionTools.WriteFile(_work, "agent-brand.json", DistributionTools.AcmeBrand);

        var properties = DistributionTools.EvaluateAgentProject(brand, "AssemblyName", "Company", "Product", "AssemblyTitle");

        properties.GetProperty("AssemblyName").GetString().Should().Be("acme-backup");
        properties.GetProperty("Company").GetString().Should().Be("Acme");
        properties.GetProperty("Product").GetString().Should().Be("Acme Backup Agent");
        properties.GetProperty("AssemblyTitle").GetString().Should().Be("Acme Backup Agent");
    }

    [Fact]
    public void DefaultBrand_TrustsExactlyTheUpdateKeysOfItsFile()
    {
        using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(DistributionTools.RepoRoot, "branding", "default", "agent-brand.json")));
        var declared = UpdateKeyFields.Count(name => file.RootElement.TryGetProperty(name, out _));

        var anchor = UpdateTrustAnchor.FromAssembly(typeof(AgentInfoFactory).Assembly);

        // Without a key in the file, the agent trusts none and refuses every remote update.
        anchor.Keys.Should().HaveCount(declared);
    }

    [Fact]
    public void RepositoryBrands_AreValid_AndNeverShareAnIdentity()
    {
        var files = Directory.GetDirectories(Path.Combine(DistributionTools.RepoRoot, "branding"))
            .Select(directory => Path.Combine(directory, "agent-brand.json"))
            .ToList();
        files.Should().HaveCountGreaterThan(1, "the default brand and the demonstration brand");

        foreach (var file in files)
        {
            var brand = Path.GetFileName(Path.GetDirectoryName(file))!;
            var result = DistributionTools.Render("linux-x64", file, Path.Combine(_work, "repository-" + brand));
            result.ExitCode.Should().Be(0, $"{brand}: {result.All}");
        }

        // Two brands on one machine must not fight over a service, a folder or an MSI upgrade chain.
        var identities = files.Select(file =>
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            return IdentityFields
                .Select(name => name + "=" + document.RootElement.GetProperty(name).GetString())
                .ToList();
        }).ToList();
        identities.SelectMany(values => values).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void TestBrand_StampsItsUpdateKeys()
    {
        var (current, next) = (new MinisignTestKey().PublicKey, new MinisignTestKey().PublicKey);
        var brand = DistributionTools.WriteFile(_work, "agent-brand.json",
            WithValues(new Dictionary<string, string> { ["updatePublicKey"] = current, ["updatePublicKeyNext"] = next }));

        var properties = DistributionTools.EvaluateAgentProject(brand, "AgentUpdatePublicKey", "AgentUpdatePublicKeyNext");

        properties.GetProperty("AgentUpdatePublicKey").GetString().Should().Be(current);
        properties.GetProperty("AgentUpdatePublicKeyNext").GetString().Should().Be(next);
        UpdateTrustAnchor.Parse(current, next).Keys.Should().HaveCount(2);
    }

    [Fact]
    public void NextUpdateKey_WithoutACurrentOne_OrEqualToIt_IsRefused()
    {
        var key = new MinisignTestKey().PublicKey;
        var cases = new Dictionary<string, Dictionary<string, string>>
        {
            ["alone"] = new() { ["updatePublicKeyNext"] = key },
            ["same"] = new() { ["updatePublicKey"] = key, ["updatePublicKeyNext"] = key },
        };

        foreach (var (name, values) in cases)
        {
            var brand = DistributionTools.WriteFile(_work, name + ".json", WithValues(values));

            var result = DistributionTools.Render("linux-x64", brand, Path.Combine(_work, name));

            result.ExitCode.Should().NotBe(0, name);
            result.All.Should().Contain("updatePublicKeyNext ", name);
        }
    }

    [Theory]
    [InlineData("linux-x64")]
    [InlineData("linux-arm64")]
    [InlineData("win-x64")]
    public void TestBrand_RendersScriptsWithItsServiceAndFolders_AndNoTraceOfTheDefaultBrand(string rid)
    {
        var brand = DistributionTools.WriteFile(_work, "agent-brand.json", DistributionTools.AcmeBrand);
        var stage = Path.Combine(_work, rid);

        var result = DistributionTools.Render(rid, brand, stage);

        result.ExitCode.Should().Be(0, result.All);
        var files = Directory.GetFiles(stage);
        var rendered = string.Concat(files.Select(File.ReadAllText));
        rendered.Should().NotContain("{{").And.NotContain("}}");
        rendered.Should().NotContainEquivalentOf("backuphub", "the brand is the only source of visible names");
        rendered.Should().Contain("Acme Backup Agent");
        if (rid == "win-x64")
        {
            Path.GetFileName(files.Single()).Should().Be("install.ps1");
            rendered.Should().Contain("'acme-backup-agent'").And.Contain("'Acme'").And.Contain("'acme-backup'");
        }
        else
        {
            files.Select(Path.GetFileName).Should().BeEquivalentTo("install.sh", "acme-backup-agent.service");
            var unit = File.ReadAllText(Path.Combine(stage, "acme-backup-agent.service"));
            unit.Should().Contain("ExecStart=/opt/acme-backup/acme-backup run --config /etc/acme-backup/agent.json");
            File.ReadAllText(Path.Combine(stage, "install.sh")).Should().Contain("DATA_DIR='/var/lib/acme-backup'");
        }
    }

    [Theory]
    [InlineData("linux-x64")]
    [InlineData("linux-arm64")]
    [InlineData("win-x64")]
    public void DefaultBrand_RendersWithThePinnedTools(string rid)
    {
        var brand = Path.Combine(DistributionTools.RepoRoot, "branding", "default", "agent-brand.json");

        var result = DistributionTools.Render(rid, brand, Path.Combine(_work, rid));

        result.ExitCode.Should().Be(0, result.All);
        var rendered = string.Concat(Directory.GetFiles(Path.Combine(_work, rid)).Select(File.ReadAllText));
        rendered.Should().Contain("restic").And.Contain("rclone").And.MatchRegex("[0-9a-f]{64}");
    }

    [Fact]
    public void LinuxUnit_DoesNotRestartAnAgentWhoseIdentityIsRefused()
    {
        var brand = Path.Combine(DistributionTools.RepoRoot, "branding", "default", "agent-brand.json");

        DistributionTools.Render("linux-x64", brand, _work).ExitCode.Should().Be(0);

        var unit = File.ReadAllText(Path.Combine(_work, "backuphub-agent.service"));
        unit.Should().Contain("Type=notify").And.Contain("Restart=on-failure").And.Contain("RestartPreventExitStatus=4");
        unit.Should().Contain("NoNewPrivileges=yes").And.NotMatchRegex("(?m)^Protect(System|Home)=");
    }

    [Fact]
    public void WindowsScript_NeverTakesTheTokenAsAParameter()
    {
        var brand = Path.Combine(DistributionTools.RepoRoot, "branding", "default", "agent-brand.json");

        DistributionTools.Render("win-x64", brand, _work).ExitCode.Should().Be(0);

        var script = File.ReadAllText(Path.Combine(_work, "install.ps1"));
        script.Should().NotMatchRegex(@"\$Token\b[^=]*,|\[string\]\$Token|\[SecureString\]\$Token", "a parameter would end up in the command line");
        script.Should().Contain("AGENT_ENROLL_TOKEN").And.Contain("--token-stdin");
    }

    // Several hostile values per brand file (one per key): the task reports every error, so each key must be named.
    // Escapes are JSON escapes: the value on disk is what the attacker would write.
    private static readonly string[][] HostileValues =
    [
        ["serviceName", "acme;rm -rf /", "Acme"],
        ["binaryName", "a", "acme backup"],
        ["displayName", "Acme's Agent", "Acme $(whoami)", "Acme `id`"],
        ["windowsCompany", "Acme;Corp"],
        ["windowsProductName", "Acme\\\\Agent", "Acme \\\"Agent\\\""],
        ["linuxInstallDir", "/opt/../etc", "/opt/acme backup", "opt/acme"],
        ["linuxConfigDir", "/etc/acme/"],
        ["linuxDataDir", "/"],
        ["msiUpgradeCode", "not-a-guid"],
        ["updatePublicKey", "RWQ" + "A;rm -rf /" + new string('A', 43), "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5"],
        ["updatePublicKeyNext", "RWQ"],
    ];

    [Fact]
    public void HostileOrMalformedValues_AreRefused_AndNothingIsRendered()
    {
        for (var round = 0; round < HostileValues.Max(v => v.Length - 1); round++)
        {
            var hostile = HostileValues.Where(v => v.Length - 1 > round).ToDictionary(v => v[0], v => v[round + 1]);
            var brand = DistributionTools.WriteFile(_work, $"hostile-{round}.json", WithValues(hostile));
            var stage = Path.Combine(_work, $"out-{round}");

            var result = DistributionTools.Render("linux-x64", brand, stage);

            result.ExitCode.Should().NotBe(0, $"round {round}");
            foreach (var key in hostile.Keys)
            {
                result.All.Should().Contain($"{key} ", $"{key} = {hostile[key]} must be refused");
            }

            Directory.Exists(stage).Should().BeFalse();
        }
    }

    [Fact]
    public void UnknownKey_MissingKey_AndMalformedJson_AreRefused()
    {
        var unknown = DistributionTools.AcmeBrand.Replace("\"windowsCompany\"", "\"windowsCompanyy\"", StringComparison.Ordinal);
        var missing = DistributionTools.AcmeBrand.Replace("  \"binaryName\": \"acme-backup\",\n", string.Empty, StringComparison.Ordinal);
        var notJson = "{ \"serviceName\": ";

        foreach (var (name, content) in new[] { ("unknown", unknown), ("missing", missing), ("malformed", notJson) })
        {
            var brand = DistributionTools.WriteFile(_work, name + ".json", content);

            var result = DistributionTools.Render("linux-x64", brand, Path.Combine(_work, name));

            result.ExitCode.Should().NotBe(0, name);
            Directory.Exists(Path.Combine(_work, name)).Should().BeFalse(name);
        }
    }

    [Fact]
    public void BrandFolderWithATraversal_IsNotFollowed()
    {
        var result = DistributionTools.Run(DistributionTools.Dotnet,
        [
            "msbuild", DistributionTools.DistributionProject, "-nologo", "-target:Render", "-p:Brand=../../tests", $"-p:StageDir={Path.Combine(_work, "out")}",
        ]);

        result.ExitCode.Should().NotBe(0);
        Directory.Exists(Path.Combine(_work, "out")).Should().BeFalse();
    }

    [Fact]
    public void PinnedTools_AreHttpsReleasesWithAFullSha256_ForEveryPackagedRuntime()
    {
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(DistributionTools.PinnedTools));

        foreach (var (tool, hostPrefix) in new[] { ("restic", "https://github.com/restic/restic/releases/download/"), ("rclone", "https://downloads.rclone.org/") })
        {
            var assets = document.RootElement.GetProperty(tool).GetProperty("assets");
            assets.EnumerateObject().Select(a => a.Name).Should().BeEquivalentTo("linux-x64", "linux-arm64", "win-x64");
            foreach (var asset in assets.EnumerateObject())
            {
                asset.Value.GetProperty("url").GetString().Should().StartWith(hostPrefix);
                asset.Value.GetProperty("sha256").GetString().Should().MatchRegex("^[0-9a-f]{64}$");
            }
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_work, recursive: true);
        }
        catch (IOException)
        {
            // A temporary folder left behind is harmless.
        }
    }

    private static string WithValues(IReadOnlyDictionary<string, string> jsonEscapedValues)
    {
        var lines = DistributionTools.AcmeBrand.Split('\n').ToList();
        foreach (var (key, value) in jsonEscapedValues)
        {
            var index = lines.FindIndex(l => l.Contains($"\"{key}\"", StringComparison.Ordinal));
            if (index >= 0)
            {
                var comma = lines[index].TrimEnd().EndsWith(',') ? "," : string.Empty;
                lines[index] = $"  \"{key}\": \"{value}\"{comma}";
            }
            else
            {
                lines.Insert(1, $"  \"{key}\": \"{value}\",");
            }
        }

        return string.Join('\n', lines);
    }
}
