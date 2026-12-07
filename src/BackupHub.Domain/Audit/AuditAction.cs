namespace BackupHub.Domain.Audit;

/// <summary>Audited events (SECURITY.md S7). Stored as text: never renumber, only add.</summary>
public enum AuditAction
{
    /// <summary>A sign-in step succeeded. <c>Details.method</c>: <c>totp</c>, <c>recovery-code</c> or <c>password</c> (second factor still to enrol).</summary>
    LoginSucceeded,

    /// <summary>A sign-in step failed. <c>Details.stage</c>: <c>password</c>, <c>totp</c> or <c>recovery-code</c>.</summary>
    LoginFailed,

    /// <summary>A sign-in attempt hit a locked-out account.</summary>
    LoginLockedOut,

    Logout,

    /// <summary>The authenticator app was verified and two-factor authentication switched on.</summary>
    TwoFactorEnabled,

    RecoveryCodesRegenerated,

    /// <summary>A wrong setup token was presented.</summary>
    SetupTokenRejected,

    /// <summary>The first administrator was created with the setup token.</summary>
    SetupCompleted,

    /// <summary>The server started in plain HTTP mode (S18).</summary>
    InsecureHttpStartup,
}
