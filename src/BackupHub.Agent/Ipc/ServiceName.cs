using System.Reflection;

namespace BackupHub.Agent.Ipc;

/// <summary>The brand's service name, stamped into the assembly at build time (build/AgentBrand.props).</summary>
public static class ServiceName
{
    public const string MetadataKey = "BackupHub.ServiceName";

    public static string Current()
    {
        var assembly = typeof(ServiceName).Assembly;
        var stamped = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == MetadataKey)?.Value;
        return string.IsNullOrWhiteSpace(stamped) ? assembly.GetName().Name!.ToLowerInvariant() : stamped;
    }
}
