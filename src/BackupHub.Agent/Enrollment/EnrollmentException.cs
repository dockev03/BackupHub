namespace BackupHub.Agent.Enrollment;

/// <summary>Why an enrolment did not happen. Never carries the token.</summary>
public enum EnrollmentFailure
{
    /// <summary>An identity is already stored: enrolling again would replace it.</summary>
    AlreadyEnrolled,

    /// <summary>The server did not present the expected CA or its name did not match: the token was not sent.</summary>
    ServerNotTrusted,

    /// <summary>The server refused the token (unknown, expired or already used).</summary>
    TokenRefused,

    /// <summary>The server refused the certificate request or the agent information.</summary>
    RequestRefused,

    /// <summary>Too many attempts from this address.</summary>
    RateLimited,

    /// <summary>The server could not be reached or failed.</summary>
    ServerUnavailable,

    /// <summary>The server answered with a certificate the agent cannot accept.</summary>
    InvalidResponse,
}

public sealed class EnrollmentException : Exception
{
    public EnrollmentException()
    {
    }

    public EnrollmentException(string message)
        : base(message)
    {
    }

    public EnrollmentException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public EnrollmentException(EnrollmentFailure failure, string message, Exception? innerException = null)
        : base(message, innerException) => Failure = failure;

    public EnrollmentFailure Failure { get; }
}
