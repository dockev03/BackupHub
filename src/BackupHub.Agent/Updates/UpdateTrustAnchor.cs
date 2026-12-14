using System.Reflection;

namespace BackupHub.Agent.Updates;

/// <summary>
/// The update keys built into the agent (F41, S11): <c>updatePublicKey</c> and, during a rotation,
/// <c>updatePublicKeyNext</c> of <c>branding/&lt;brand&gt;/agent-brand.json</c>, stamped by build/AgentBrand.props.
/// An agent built without a key trusts nothing and refuses every update.
/// </summary>
public sealed class UpdateTrustAnchor
{
    public const string PublicKeyMetadata = "BackupHub.UpdatePublicKey";
    public const string NextPublicKeyMetadata = "BackupHub.UpdatePublicKeyNext";

    private UpdateTrustAnchor(IReadOnlyList<UpdatePublicKey> keys) => Keys = keys;

    public IReadOnlyList<UpdatePublicKey> Keys { get; }

    /// <summary>Reads the keys of the brand the agent was built with.</summary>
    public static UpdateTrustAnchor FromAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToList();
        return Parse(
            metadata.FirstOrDefault(a => a.Key == PublicKeyMetadata)?.Value,
            metadata.FirstOrDefault(a => a.Key == NextPublicKeyMetadata)?.Value);
    }

    /// <summary>Empty values are ignored; a malformed key is a build error that must not go unnoticed.</summary>
    public static UpdateTrustAnchor Parse(params string?[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var parsed = new List<UpdatePublicKey>();
        foreach (var text in keys.Where(k => !string.IsNullOrEmpty(k)))
        {
            if (!UpdatePublicKey.TryParse(text, out var key))
            {
                throw new InvalidOperationException("An update public key built into the agent is not a minisign public key.");
            }

            parsed.Add(key);
        }

        return new UpdateTrustAnchor(parsed);
    }

    internal UpdatePublicKey? Find(ReadOnlySpan<byte> keyId)
    {
        foreach (var key in Keys)
        {
            if (key.KeyId.Span.SequenceEqual(keyId))
            {
                return key;
            }
        }

        return null;
    }
}
