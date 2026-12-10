using BackupHub.Contracts.V1;
using Google.Protobuf.Reflection;

namespace BackupHub.Agent.Tests.Browsing;

/// <summary>
/// Phase 03 acceptance criterion « aucune commande permettant de lire le contenu d'un fichier n'existe dans le
/// protocole », as an automated review: a new server command or a byte field fails here and must be reviewed.
/// </summary>
public sealed class BrowsingContractTests
{
    [Fact]
    public void TheServerCommands_AreAClosedSet()
    {
        var commands = ServerMessage.Descriptor.Oneofs.Single(o => o.Name == "payload").Fields.Select(f => f.Name);

        commands.Should().BeEquivalentTo(["welcome", "list_directory", "test_destination", "run_job_now", "cancel_run"]);
    }

    /// <summary>
    /// 04c-2: a run carries what to back up, never a secret (fetched with GetJobSecrets, S5) nor a command: no hook,
    /// no restic option, before phase 05.
    /// </summary>
    [Fact]
    public void RunJobNow_CarriesTheJobDefinitionOnly()
    {
        RunJobNow.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("job");
        JobDefinition.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name)
            .Should().Equal("job_id", "name", "enabled", "sources", "excludes", "destination_id", "bandwidth");
        CancelRun.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("run_id");
    }

    /// <summary>
    /// 04d-2: the upload limit is numbers and a time zone: no restic option as text, so the server cannot pass a flag
    /// through it (SECURITY.md S4). The only string is the IANA time zone, which the agent looks up and never runs.
    /// </summary>
    [Fact]
    public void TheBandwidthLimit_CarriesNumbersAndATimeZoneOnly()
    {
        BandwidthLimit.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("default_kib_per_second", "time_zone", "windows");
        BandwidthWindow.Descriptor.Fields.InDeclarationOrder().Should().OnlyContain(f => f.FieldType == FieldType.Int32);
    }

    /// <summary>04c-2: progress carries counters, never a file name.</summary>
    [Fact]
    public void Progress_CarriesNoFileName()
    {
        ProgressInfo.Descriptor.Fields.InDeclarationOrder().Should().OnlyContain(f => f.FieldType != FieldType.String);
    }

    /// <summary>04a-2: a test names its destination only; the secrets never travel on the stream (S5).</summary>
    [Fact]
    public void TestDestination_CarriesTheDestinationIdOnly()
    {
        TestDestination.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("destination_id");
    }

    [Fact]
    public void NoServerCommand_CarriesOrAsksForContent()
    {
        FieldsReachableFrom(ServerMessage.Descriptor).Should().NotContain(f => f.FieldType == FieldType.Bytes);
    }

    [Fact]
    public void AListing_CarriesMetadataOnly()
    {
        FsEntry.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name)
            .Should().Equal("name", "type", "size_bytes", "modified_unix_ms", "readable");
        FieldsReachableFrom(CommandResponse.Descriptor).Should().NotContain(f => f.FieldType == FieldType.Bytes);
    }

    private static List<FieldDescriptor> FieldsReachableFrom(MessageDescriptor root)
    {
        var seen = new HashSet<string>();
        var fields = new List<FieldDescriptor>();
        var pending = new Stack<MessageDescriptor>([root]);
        while (pending.Count > 0)
        {
            var message = pending.Pop();
            if (!seen.Add(message.FullName))
            {
                continue;
            }

            foreach (var field in message.Fields.InDeclarationOrder())
            {
                fields.Add(field);
                if (field.FieldType == FieldType.Message)
                {
                    pending.Push(field.MessageType);
                }
            }
        }

        return fields;
    }
}
