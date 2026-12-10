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

        commands.Should().BeEquivalentTo(["welcome", "list_directory", "test_destination"]);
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
