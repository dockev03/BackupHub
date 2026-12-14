// The helpers of these tests carry TestContext.Current.CancellationToken; the Timeout turns a blocked pipe into a failure.
#pragma warning disable xUnit1069
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using BackupHub.Agent.Ipc;

namespace BackupHub.Agent.Tests.Ipc;

/// <summary>
/// Phase 09, sub-step 09a: the access rules of the Windows pipe and the reading of the caller's token. They run on the
/// Windows job of the CI; elsewhere there is no such pipe to check.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPipeTests
{
    private static SecurityIdentifier Sid(WellKnownSidType type) => new(type, null);

    // Windows adds the Synchronize right to a pipe's rules: it is not part of what the rule grants here.
    [Fact(Timeout = 60_000)]
    public void ThePipe_GivesSystemAndAdministratorsFullControl_AndAuthenticatedUsersReadWrite()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows access control lists.");
        var rules = WindowsPipeServerFactory.BuildSecurity().GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .Select(r => (Sid: (SecurityIdentifier)r.IdentityReference, r.AccessControlType, PipeAccessRights: r.PipeAccessRights & ~PipeAccessRights.Synchronize))
            .ToList();

        rules.Should().Contain((Sid(WellKnownSidType.LocalSystemSid), AccessControlType.Allow, PipeAccessRights.FullControl & ~PipeAccessRights.Synchronize));
        rules.Should().Contain((Sid(WellKnownSidType.BuiltinAdministratorsSid), AccessControlType.Allow, PipeAccessRights.FullControl & ~PipeAccessRights.Synchronize));
        rules.Should().Contain((Sid(WellKnownSidType.AuthenticatedUserSid), AccessControlType.Allow, PipeAccessRights.ReadWrite & ~PipeAccessRights.Synchronize));
        rules.Where(r => r.AccessControlType == AccessControlType.Allow).Select(r => r.Sid)
            .Should().BeEquivalentTo([Sid(WellKnownSidType.LocalSystemSid), Sid(WellKnownSidType.BuiltinAdministratorsSid), Sid(WellKnownSidType.AuthenticatedUserSid)], "nobody else is allowed");
    }

    [Fact(Timeout = 60_000)]
    public void ThePipe_RefusesEveryNetworkLogon_AndOnlyTheFirstInstanceIsExclusive()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows access control lists.");
        var rules = WindowsPipeServerFactory.BuildSecurity().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();

        rules.Should().ContainSingle(r => r.AccessControlType == AccessControlType.Deny)
            .Which.IdentityReference.Should().Be(Sid(WellKnownSidType.NetworkSid));

        var name = "bh-acl-" + Guid.NewGuid().ToString("N");
        var factory = new WindowsPipeServerFactory(name);
        using var first = factory.Create();
        using var second = factory.Create();
        var another = () => new WindowsPipeServerFactory(name).Create();

        another.Should().Throw<UnauthorizedAccessException>("another process cannot take the name of the pipe");
    }

    [Fact(Timeout = 60_000)]
    public async Task TheCallerOfTheCurrentUser_IsReadFromItsToken()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows access control lists.");
        var name = "bh-id-" + Guid.NewGuid().ToString("N");
        var step = TimeSpan.FromSeconds(15);
        var ct = TestContext.Current.CancellationToken;
        using var server = new WindowsPipeServerFactory(name).Create();
        var accepted = server.WaitForConnectionAsync(ct);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        await client.ConnectAsync(10_000, ct).WaitAsync(step, ct);
        await accepted.WaitAsync(step, ct);
        // Windows lets a server impersonate its client only after the client has written something.
        // The pipe has no buffer: a write completes only when the server is reading, as the real server always is.
        var read = server.ReadAsync(new byte[1], ct).AsTask();
        await client.WriteAsync(new byte[] { (byte)'x' }, ct).AsTask().WaitAsync(step, ct);
        (await read.WaitAsync(step, ct)).Should().Be(1);

        var caller = new WindowsCallerIdentityResolver().Resolve(server);

        caller.Should().NotBeNull();
        caller!.Name.Should().Be(WindowsIdentity.GetCurrent().Name);
        var current = WindowsIdentity.GetCurrent();
        var expected = current.IsSystem || (current.Groups?.Contains(Sid(WellKnownSidType.BuiltinAdministratorsSid)) ?? false);
        caller.Level.Should().Be(expected ? CallerLevel.Administrator : CallerLevel.User);
    }
}
