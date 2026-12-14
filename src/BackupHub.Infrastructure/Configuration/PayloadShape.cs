using BackupHub.Application.Configuration;

namespace BackupHub.Infrastructure.Configuration;

/// <summary>
/// The structure the import relies on before any rule: no list, entry or nested settings left null by a file that
/// was built by hand. The content itself is validated entry by entry, by the rules of each API.
/// </summary>
internal static class PayloadShape
{
    public static bool IsValid(ConfigurationPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return All(payload.Agents, a => a.Name is not null && a.Hostname is not null)
            && All(payload.Labels, l => l.Kind is not null && l.Name is not null && l.Color is not null && l.AgentIds is not null)
            && All(payload.Destinations, d => d.Name is not null && d.RootFolder is not null && (d.Secrets is null || (d.Secrets.ClientId is not null && d.Secrets.ClientSecret is not null && d.Secrets.Scope is not null)))
            && All(payload.Repositories, r => r.Path is not null && r.Integrity is not null)
            && All(payload.DatabaseInstances, i => i.Settings is not null)
            && All(payload.Jobs, j => j.Settings is not null && j.RestoreTest is not null)
            && All(payload.JobTemplates, t => t.Settings is not null)
            && All(payload.Channels, c => c.Type is not null && c.Name is not null && c.Recipients is not null && c.Recipients.All(r => r is not null))
            && All(payload.Rules, r => r.Settings is not null)
            && All(payload.MessageTemplates, t => t.Event is not null && t.Locale is not null && t.Kind is not null && t.Content is not null)
            && (payload.Email is null || (payload.Email.Host is not null && payload.Email.Security is not null && payload.Email.FromAddress is not null))
            && (payload.Brand is null || (payload.Brand.Overrides is not null && payload.Brand.Overrides.Values.All(v => v is not null)
                && All(payload.Brand.Assets, a => a.Slot is not null && a.Data is not null)));
    }

    private static bool All<T>(IReadOnlyList<T>? items, Func<T, bool> check)
        where T : class =>
        items is not null && items.All(item => item is not null && check(item));
}
