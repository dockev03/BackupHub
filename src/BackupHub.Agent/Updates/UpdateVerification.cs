using System.Text;

namespace BackupHub.Agent.Updates;

/// <summary>What the package must fit: this agent's product (brand service name), platform and version.</summary>
/// <param name="AllowDowngrade">Local setting <c>updates.allowDowngrade</c>: accepts a version that is not newer.</param>
public sealed record UpdateExpectation(string Product, string Platform, string CurrentVersion, bool AllowDowngrade);

/// <summary>Why a package was refused, in the order of the checks.</summary>
public enum UpdateRejection
{
    None,

    /// <summary>The agent was built without an update key.</summary>
    NoTrustedKey,

    MalformedSignature,

    /// <summary>A legacy minisign signature of the whole file ("Ed"), not of its BLAKE2b-512 hash ("ED").</summary>
    UnsupportedAlgorithm,

    /// <summary>The signature names a key id that is not built into the agent.</summary>
    UnknownKey,

    InvalidCommentSignature,

    /// <summary>The signed comment is not <c>product=… version=X.Y.Z rid=…</c>.</summary>
    MalformedComment,

    WrongProduct,

    WrongPlatform,

    /// <summary>The version is not newer than the running one and the agent does not allow a downgrade.</summary>
    NotNewer,

    /// <summary>The SHA-256 announced by the server is malformed or is not the package's.</summary>
    ChecksumMismatch,

    InvalidSignature,
}

/// <summary>Outcome of <see cref="UpdatePackageVerifier"/>; <see cref="ReasonCode"/> is the stable code reported and logged.</summary>
public sealed record UpdateVerification(UpdateRejection Rejection, string? Version)
{
    public bool Accepted => Rejection == UpdateRejection.None;

    public string ReasonCode => Rejection == UpdateRejection.None ? "accepted" : SnakeCase(Rejection.ToString());

    internal static UpdateVerification Refused(UpdateRejection rejection) => new(rejection, null);

    private static string SnakeCase(string name)
    {
        var builder = new StringBuilder(name.Length + 8);
        foreach (var c in name)
        {
            if (char.IsUpper(c) && builder.Length > 0)
            {
                builder.Append('_');
            }

            builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }
}
