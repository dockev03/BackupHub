using BackupHub.Agent.Configuration;
using BackupHub.Agent.Ipc;

namespace BackupHub.Agent.Tests.Ipc;

/// <summary>
/// Phase 09, sub-step 09a: the contract of the local pipe is a closed set. This test is the guard: a request cannot be
/// added (and above all not one that stops, pauses or reconfigures the agent) without changing this list on purpose.
/// </summary>
public sealed class IpcContractTests
{
    [Fact]
    public void TheRequestsAreExactlyTheFiveOfTheContract()
    {
        IpcRequestKinds.All.Should().BeEquivalentTo(["GetStatus", "SubscribeEvents", "RunJobNow", "CancelRun", "GetLogPath"]);
    }

    [Theory]
    [InlineData("Stop")]
    [InlineData("Shutdown")]
    [InlineData("Quit")]
    [InlineData("Pause")]
    [InlineData("DisableJob")]
    [InlineData("SetConfig")]
    [InlineData("GetSecrets")]
    [InlineData("Browse")]
    [InlineData("getstatus")]
    [InlineData("")]
    public void NoRequestStopsOrReconfiguresTheAgent_EvenForAnAdministrator(string type)
    {
        IpcRequestKinds.All.Should().NotContain(type);
        foreach (var policy in Enum.GetValues<TrayRunPolicy>())
        {
            IpcAuthorization.IsAllowed(type, CallerLevel.Administrator, policy).Should().BeFalse();
        }
    }

    [Fact]
    public void ARequest_RoundTripsAsOneLineOfCamelCaseJson()
    {
        var json = IpcJson.Serialize(new IpcRequest(IpcProtocol.Version, IpcRequestKinds.RunJobNow, "0193c6a4-0000-7000-8000-000000000011"));

        json.Should().Be("""{"v":1,"type":"RunJobNow","jobId":"0193c6a4-0000-7000-8000-000000000011"}""");
        json.Should().NotContain("\n");
        IpcJson.TryParseRequest(json).Should().Be(new IpcRequest(1, "RunJobNow", "0193c6a4-0000-7000-8000-000000000011"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"v":"one","type":"GetStatus"}""")]
    [InlineData("""{"v":1}""")]
    public void AnUnreadableRequest_IsNull_NeverAnException(string json)
    {
        IpcJson.TryParseRequest(json).Should().BeNull();
    }

    [Fact]
    public void AResponse_RoundTrips_WithEnumsAsText()
    {
        var jobId = Guid.NewGuid();
        var response = new IpcResponse
        {
            Ok = true,
            Status = new IpcStatus(
                IpcConnectionState.Disconnected,
                "1.2.3",
                [new IpcJobStatus(jobId, "Documents", true, null, IpcRunOutcome.Failed, DateTimeOffset.UnixEpoch, null)],
                null,
                "https://backup.example:9443"),
        };

        var json = IpcJson.Serialize(response);

        json.Should().Contain("\"connection\":\"Disconnected\"").And.Contain("\"lastOutcome\":\"Failed\"");
        IpcJson.TryParseResponse(json)!.Status!.Jobs.Single().JobId.Should().Be(jobId);
        IpcJson.TryParseResponse(json)!.Status!.ServerUrl.Should().Be("https://backup.example:9443");
    }

    [Fact]
    public void ThePipeName_FollowsTheBrandsServiceName()
    {
        IpcProtocol.PipeName("acme-backup").Should().Be("acme-backup.ipc");
        IpcProtocol.PipeName("other-brand").Should().NotBe(IpcProtocol.PipeName("acme-backup"));
        ServiceName.Current().Should().NotBeNullOrWhiteSpace();
    }
}

/// <summary>Who may call what: the table of docs/WINDOWS-CLIENT.md, in full.</summary>
public sealed class IpcAuthorizationTests
{
    [Theory]
    [InlineData(CallerLevel.User)]
    [InlineData(CallerLevel.Administrator)]
    public void TheStatus_IsOpenToEveryLocalUser_WhateverAllowRunNowSays(CallerLevel caller)
    {
        foreach (var policy in Enum.GetValues<TrayRunPolicy>())
        {
            IpcAuthorization.IsAllowed(IpcRequestKinds.GetStatus, caller, policy).Should().BeTrue();
            IpcAuthorization.IsAllowed(IpcRequestKinds.SubscribeEvents, caller, policy).Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(TrayRunPolicy.None, CallerLevel.Administrator, false)]
    [InlineData(TrayRunPolicy.None, CallerLevel.User, false)]
    [InlineData(TrayRunPolicy.Admins, CallerLevel.Administrator, true)]
    [InlineData(TrayRunPolicy.Admins, CallerLevel.User, false)]
    [InlineData(TrayRunPolicy.Everyone, CallerLevel.Administrator, true)]
    [InlineData(TrayRunPolicy.Everyone, CallerLevel.User, true)]
    public void StartingAndStoppingABackup_FollowAllowRunNow(TrayRunPolicy policy, CallerLevel caller, bool allowed)
    {
        IpcAuthorization.IsAllowed(IpcRequestKinds.RunJobNow, caller, policy).Should().Be(allowed);
        IpcAuthorization.IsAllowed(IpcRequestKinds.CancelRun, caller, policy).Should().Be(allowed);
    }

    [Theory]
    [InlineData(TrayRunPolicy.None)]
    [InlineData(TrayRunPolicy.Admins)]
    [InlineData(TrayRunPolicy.Everyone)]
    public void TheLogPath_IsForAdministratorsOnly_WhateverAllowRunNowSays(TrayRunPolicy policy)
    {
        IpcAuthorization.IsAllowed(IpcRequestKinds.GetLogPath, CallerLevel.Administrator, policy).Should().BeTrue();
        IpcAuthorization.IsAllowed(IpcRequestKinds.GetLogPath, CallerLevel.User, policy).Should().BeFalse();
    }
}
