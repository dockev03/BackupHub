using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Browsing;

/// <summary>A refused or failed browsing request, answered with <see cref="Status"/> and a message without secret.</summary>
public sealed class BrowsingException : Exception
{
    public BrowsingException()
    {
    }

    public BrowsingException(string message)
        : base(message)
    {
    }

    public BrowsingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public BrowsingException(ResponseStatus status, string message)
        : base(message)
    {
        Status = status;
    }

    public BrowsingException(ResponseStatus status, string message, Exception innerException)
        : base(message, innerException)
    {
        Status = status;
    }

    public ResponseStatus Status { get; } = ResponseStatus.ErrorInternal;
}
