namespace BackupHub.Domain.Jobs;

/// <summary>A template shipped with the server (F40): read-only, the same for every tenant, with a fixed id.</summary>
public sealed record BuiltInJobTemplate(Guid Id, string Key, string Name, string Description, IReadOnlyList<TemplateParameter> Parameters, JobTemplateDefinition Definition);

/// <summary>
/// The four templates of PHASE-10, not stored: to change one, create a template from it. A parameter has no discovery on the
/// agent: its value is typed when the template is applied (decision 10a-1). The paths still have to be within the
/// roots the agent declared.
/// </summary>
public static class BuiltInJobTemplates
{
    private static readonly JobScheduleInput Nightly = new("0 2 * * *", "Europe/Paris", true);

    private static readonly RetentionInput Standard = new(null, 7, 4, 6, null, "weekly");

    public static IReadOnlyList<BuiltInJobTemplate> All { get; } =
    [
        new(
            Guid.Parse("00000000-0000-4000-8000-0000000f4001"),
            "docker-volumes",
            "Docker volumes",
            "The volumes of a Docker host, every night.",
            [new TemplateParameter("dockerVolumesRoot", "/var/lib/docker/volumes")],
            new JobTemplateDefinition([new JobSourceInput(JobSource.PathType, "{dockerVolumesRoot}")], Schedule: Nightly, Retention: Standard)),
        new(
            Guid.Parse("00000000-0000-4000-8000-0000000f4002"),
            "container-databases",
            "Container databases",
            "A Docker Compose project: its folder and its .env files, every night.",
            [new TemplateParameter("project", null)],
            new JobTemplateDefinition([new JobSourceInput(JobSource.ComposeType, null, Project: "{project}", IncludeEnvFiles: true)], Schedule: Nightly, Retention: Standard)),
        new(
            Guid.Parse("00000000-0000-4000-8000-0000000f4003"),
            "windows-user-profile",
            "Windows user profile",
            "The profile folder of a Windows user, without temporary files, every night.",
            [new TemplateParameter("user", null)],
            new JobTemplateDefinition(
                [new JobSourceInput(JobSource.PathType, @"C:\Users\{user}")],
                [@"C:\Users\{user}\AppData\Local\Temp", "*.tmp", "$RECYCLE.BIN"],
                Schedule: Nightly,
                Retention: Standard)),
        new(
            Guid.Parse("00000000-0000-4000-8000-0000000f4004"),
            "etc-folder",
            "/etc folder",
            "The configuration of a Linux host, every night.",
            [],
            new JobTemplateDefinition([new JobSourceInput(JobSource.PathType, "/etc")], Schedule: Nightly, Retention: new RetentionInput(null, 14, 8, 6, null, "weekly"))),
    ];

    public static BuiltInJobTemplate? Find(Guid id) => All.FirstOrDefault(t => t.Id == id);
}
