using System.Text.Json;
using System.Text.Json.Serialization;

namespace BackupHub.Agent.Ipc;

/// <summary>A request of the tray client. <see cref="JobId"/> is used by <c>RunJobNow</c> only.</summary>
public sealed record IpcRequest(int V, string Type, string? JobId = null);

/// <summary>An answer, or one event of a subscription. Only the fields of the request's answer are set.</summary>
public sealed record IpcResponse
{
    public int V { get; init; } = IpcProtocol.Version;

    public bool Ok { get; init; }

    /// <summary>One of <see cref="IpcErrors"/> when <see cref="Ok"/> is false.</summary>
    public string? Error { get; init; }

    public IpcStatus? Status { get; init; }

    /// <summary>The run <c>RunJobNow</c> started, or the one <c>CancelRun</c> asked to stop.</summary>
    public Guid? RunId { get; init; }

    public string? LogPath { get; init; }

    public IpcEvent? Event { get; init; }

    public static IpcResponse Failure(string error) => new() { Ok = false, Error = error };
}

/// <summary>How the agent connects to the server. The tray never talks to the server itself.</summary>
public enum IpcConnectionState
{
    Connected,
    Disconnected,
}

/// <summary>The last end of a job on this machine.</summary>
public enum IpcRunOutcome
{
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>
/// What the tray shows: the state of the agent and of the jobs of this machine. <see cref="ServerUrl"/> is the address
/// of the web console (the <c>consoleUrl</c> of <c>agent.json</c>, else the public address the server gave), so that
/// the tray can open it without ever talking to the server; null when there is none. Never the agents channel.
/// </summary>
public sealed record IpcStatus(
    IpcConnectionState Connection,
    string AgentVersion,
    IReadOnlyList<IpcJobStatus> Jobs,
    IpcRunProgress? Running,
    string? ServerUrl = null);

/// <summary>A job of this machine, as the server last scheduled it.</summary>
public sealed record IpcJobStatus(
    Guid JobId,
    string Name,
    bool Enabled,
    DateTimeOffset? LastSuccess,
    IpcRunOutcome? LastOutcome,
    DateTimeOffset? LastFinished,
    DateTimeOffset? NextRun);

/// <summary>The run in progress. <see cref="Percent"/> is null until restic reports one.</summary>
public sealed record IpcRunProgress(Guid RunId, Guid JobId, DateTimeOffset StartedAt, double? Percent);

public enum IpcEventKind
{
    Started,
    Progress,
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>A change of a run, pushed to a subscriber. Never a file name, never an error text.</summary>
public sealed record IpcEvent(IpcEventKind Kind, Guid RunId, Guid JobId, DateTimeOffset At, double? Percent);

/// <summary>The one serializer of the contract: camelCase, enums as text, no reflection (trim and AOT safe).</summary>
public static class IpcJson
{
    public static JsonSerializerOptions Options => IpcJsonContext.Default.Options;

    public static string Serialize(IpcRequest request) => JsonSerializer.Serialize(request, IpcJsonContext.Default.IpcRequest);

    public static string Serialize(IpcResponse response) => JsonSerializer.Serialize(response, IpcJsonContext.Default.IpcResponse);

    /// <returns>Null when <paramref name="json"/> is not a well-formed request.</returns>
    public static IpcRequest? TryParseRequest(string json)
    {
        try
        {
            var request = JsonSerializer.Deserialize(json, IpcJsonContext.Default.IpcRequest);
            return request?.Type is null ? null : request;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <returns>Null when <paramref name="json"/> is not a well-formed response.</returns>
    public static IpcResponse? TryParseResponse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, IpcJsonContext.Default.IpcResponse);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
internal sealed partial class IpcJsonContext : JsonSerializerContext;
