using System.Text.RegularExpressions;

namespace BackupHub.Domain.Updates;

/// <summary>
/// A signed agent package uploaded by an administrator (10b-2, F41): the file (an agent executable for Linux, the MSI
/// for Windows) and its minisign signature. The server reads the signed comment to know the product, version and
/// platform, but trusts nothing: only the agent checks the signature, with the key built into it (S11, ADR-0011).
/// </summary>
public sealed partial class AgentUpdatePackage
{
    public const int SignatureMaxLength = 2048;

    public const int ProductMaxLength = 64;

    /// <summary>The platforms an agent is built for.</summary>
    public static readonly IReadOnlySet<string> KnownRids = new HashSet<string>(StringComparer.Ordinal) { "linux-x64", "linux-arm64", "win-x64" };

    private AgentUpdatePackage()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    /// <summary>The brand's service name the package claims (<c>product=</c> of the signed comment).</summary>
    public string Product { get; private init; } = string.Empty;

    /// <summary><c>X.Y.Z</c>.</summary>
    public string Version { get; private init; } = string.Empty;

    /// <summary><c>linux-x64</c>, <c>linux-arm64</c> or <c>win-x64</c>.</summary>
    public string Rid { get; private init; } = string.Empty;

    public long SizeBytes { get; private init; }

    /// <summary>Lowercase hexadecimal SHA-256 of the file, computed by the server at upload.</summary>
    public string Sha256 { get; private init; } = string.Empty;

    /// <summary>The <c>.minisig</c> file, sent as is to the agent.</summary>
    public string Signature { get; private init; } = string.Empty;

    public Guid UploadedBy { get; private init; }

    public DateTimeOffset UploadedAt { get; private init; }

    public static AgentUpdatePackage Create(Guid id, Guid tenantId, SignedPackageInfo info, long sizeBytes, string sha256, string signature, Guid uploadedBy, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(info);
        return new AgentUpdatePackage
        {
            Id = id,
            TenantId = tenantId,
            Product = info.Product,
            Version = info.Version,
            Rid = info.Rid,
            SizeBytes = sizeBytes,
            Sha256 = sha256,
            Signature = signature,
            UploadedBy = uploadedBy,
            UploadedAt = now,
        };
    }

    /// <summary>The runtime of an agent as it reports itself (<c>os</c> and <c>arch</c> of <c>AgentInfo</c>).</summary>
    public static string RidOf(string os, string arch) => (os == "windows" ? "win" : os) + "-" + arch;

    /// <summary>
    /// Reads the signed comment of a <c>.minisig</c> file (<c>trusted comment: product=… version=X.Y.Z rid=…</c>). Only
    /// its form: whether it is genuine is the agent's to decide. Null when the file is not of that form.
    /// </summary>
    public static SignedPackageInfo? ReadSignature(string? signature)
    {
        if (signature is null || signature.Length is 0 or > SignatureMaxLength)
        {
            return null;
        }

        var lines = signature.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');
        if (lines.Length != 4 || !lines[2].StartsWith("trusted comment: ", StringComparison.Ordinal))
        {
            return null;
        }

        string? product = null, version = null, rid = null;
        foreach (var field in lines[2]["trusted comment: ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = field.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0)
            {
                return null;
            }

            var value = field[(separator + 1)..];
            switch (field[..separator])
            {
                case "product" when product is null: product = value; break;
                case "version" when version is null: version = value; break;
                case "rid" when rid is null: rid = value; break;
                default: return null;
            }
        }

        return product is not null && ProductPattern().IsMatch(product)
            && version is not null && VersionPattern().IsMatch(version)
            && rid is not null && KnownRids.Contains(rid)
            ? new SignedPackageInfo(product, version, rid)
            : null;
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProductPattern();

    [GeneratedRegex(@"\A[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
}

/// <summary>What the signed comment of a package claims.</summary>
public sealed record SignedPackageInfo(string Product, string Version, string Rid);
