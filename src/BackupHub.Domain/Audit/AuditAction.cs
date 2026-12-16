namespace BackupHub.Domain.Audit;

/// <summary>Audited events (SECURITY.md S7). Stored as text: never renumber, only add.</summary>
public enum AuditAction
{
    /// <summary>A sign-in step succeeded. <c>Details.method</c>: <c>totp</c>, <c>passkey</c>, <c>recovery-code</c> or <c>password</c> (second factor still to enrol).</summary>
    LoginSucceeded,

    /// <summary>A sign-in step failed. <c>Details.stage</c>: <c>password</c>, <c>totp</c>, <c>passkey</c> or <c>recovery-code</c>.</summary>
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

    /// <summary>Brand texts were changed. <c>Details.fields</c>: the names of the settings now overridden (never values).</summary>
    BrandUpdated,

    /// <summary>A brand image was uploaded. <c>Details.slot</c>, <c>Details.type</c>, <c>Details.size</c>.</summary>
    BrandAssetUploaded,

    /// <summary>A brand image upload was refused (type or size). <c>Details.slot</c>.</summary>
    BrandAssetRejected,

    /// <summary>An uploaded brand image was removed. <c>Details.slot</c>.</summary>
    BrandAssetRemoved,

    /// <summary>Every brand override and uploaded image was dropped.</summary>
    BrandReset,

    /// <summary>An enrollment token was created. <c>Details.tokenId</c>, <c>Details.expiresAt</c> (never the token).</summary>
    EnrollmentTokenCreated,

    /// <summary>An agent enrolled with a token. <c>Details.tokenId</c>, <c>Details.os</c>, <c>Details.arch</c>.</summary>
    AgentEnrolled,

    /// <summary>An enrollment was refused. <c>Details.reason</c>: <c>token</c> (unknown, expired or used) or <c>request</c> (certificate request).</summary>
    AgentEnrollmentRefused,

    /// <summary>An agent renewed its certificate. <c>Details.serialNumber</c>, <c>Details.notAfter</c> of the new certificate.</summary>
    AgentCertificateRenewed,

    /// <summary>An administrator revoked an agent. <c>Details.certificates</c>: the number of certificates revoked with it.</summary>
    AgentRevoked,

    /// <summary>An administrator renamed an agent. <c>Details.from</c>, <c>Details.to</c>.</summary>
    AgentRenamed,

    /// <summary>A group or a tag was created. <c>Details.kind</c> (<c>Group</c> or <c>Tag</c>), <c>Details.labelId</c>.</summary>
    AgentLabelCreated,

    /// <summary>A group or a tag was renamed or recoloured. <c>Details.kind</c>, <c>Details.labelId</c>.</summary>
    AgentLabelUpdated,

    /// <summary>A group or a tag was deleted, and taken off its agents. <c>Details.kind</c>, <c>Details.labelId</c>, <c>Details.agents</c>.</summary>
    AgentLabelDeleted,

    /// <summary>The groups or the tags of an agent were replaced. <c>Details.kind</c>, <c>Details.labels</c>: how many it now carries.</summary>
    AgentLabelsAssigned,

    /// <summary>
    /// A user browsed a directory of an agent and the agent answered (<c>Success</c> false when it refused).
    /// <c>Target</c>: the path, empty for the list of roots. <c>Details.path</c>: the whole path,
    /// <c>Details.status</c>: the agent's answer. Aggregated: at most one entry per minute per user, agent, path and
    /// outcome.
    /// </summary>
    AgentDirectoryBrowsed,

    /// <summary>A destination was created. <c>Target</c>: its name. <c>Details.destinationId</c>, <c>Details.type</c>. Never the OAuth client secret.</summary>
    DestinationCreated,

    /// <summary>A destination was renamed or its folder changed. <c>Details.destinationId</c>, <c>Details.type</c>.</summary>
    DestinationUpdated,

    /// <summary>A destination was deleted. <c>Details.destinationId</c>, <c>Details.type</c>.</summary>
    DestinationDeleted,

    /// <summary>A token was stored on a destination. <c>Details.method</c>: <c>oauth</c> or <c>paste</c>. Never the token.</summary>
    DestinationAuthorized,

    /// <summary>The OAuth flow of a destination failed. <c>Details.reason</c>: a stable code (<c>state_invalid</c>, <c>denied</c>, <c>exchange_failed</c>, <c>no_refresh_token</c>).</summary>
    DestinationAuthorizationFailed,

    /// <summary>A user tested a destination through an agent; <c>Success</c> is the test's result.</summary>
    DestinationTested,

    /// <summary>An agent asked for a destination's secrets (granted, or refused without a pending test).</summary>
    DestinationSecretsIssued,

    /// <summary>A backup job was created. <c>Target</c>: its name. <c>Details.jobId</c>, <c>Details.destinationId</c>.</summary>
    JobCreated,

    /// <summary>A backup job was changed. <c>Details.jobId</c>, <c>Details.revision</c>.</summary>
    JobUpdated,

    /// <summary>A backup job was deleted (its repository and backups stay). <c>Details.jobId</c>.</summary>
    JobDeleted,

    /// <summary>A restic repository was created with the first job of an agent on a destination. <c>Details.repositoryId</c>. Never the password.</summary>
    RepositoryCreated,

    /// <summary>A user asked to see a repository's password, with a TOTP code; <c>Success</c> is false for a wrong code. Never the password.</summary>
    RepositoryPasswordRevealed,

    /// <summary>An agent asked for a job's secrets (granted, or refused with <c>Details.reason</c>). <c>Details.jobId</c>, <c>Details.runId</c>.</summary>
    JobSecretsIssued,

    /// <summary>A user started a job now; <c>Success</c> is the agent's acceptance. <c>Details.jobId</c>, <c>Details.runId</c> when accepted, <c>Details.result</c>.</summary>
    RunStarted,

    /// <summary>A backup was started from the tray client on the machine (09a), reported by the agent. <c>Details.jobId</c>, <c>Details.runId</c>, <c>Details.trigger</c> = <c>local_tray</c>.</summary>
    LocalRunStarted,

    /// <summary>A user asked to cancel a run; <c>Success</c> is the agent's acknowledgement. <c>Details.runId</c>, <c>Details.jobId</c>, <c>Details.result</c>.</summary>
    RunCancelRequested,

    /// <summary>A user asked for a measure of a repository (F13); <c>Success</c> when it was asked to the agent. <c>Details.repositoryId</c>, <c>Details.result</c>.</summary>
    RepositoryStatsRequested,

    /// <summary>The SMTP server was configured (F36). <c>Details.host</c>, <c>Details.port</c>, <c>Details.passwordChanged</c>. Never the password.</summary>
    EmailSettingsUpdated,

    /// <summary>A test e-mail was sent from Administration > E-mail; <c>Success</c> is the server's acceptance. <c>Details.code</c> when refused.</summary>
    EmailTestSent,

    /// <summary>The alert thresholds were changed. <c>Details.quotaWarningPercent</c>, <c>Details.lateFactor</c>.</summary>
    AlertThresholdsUpdated,

    /// <summary>A user asked an agent for its Docker discovery (F02); <c>Success</c> when the agent's answer was stored. <c>Details.result</c>, <c>Details.containers</c>, <c>Details.projects</c>.</summary>
    DockerDiscoveryRequested,

    /// <summary>A database instance was created (F01). <c>Details.instanceId</c>, <c>Details.engine</c>, <c>Details.mode</c>, <c>Details.passwordStored</c>. Never the password.</summary>
    DatabaseInstanceCreated,

    /// <summary>A database instance was changed. <c>Details.instanceId</c>, <c>Details.revision</c>, <c>Details.passwordChanged</c>. Never the password.</summary>
    DatabaseInstanceUpdated,

    /// <summary>A database instance was deleted. <c>Details.instanceId</c>.</summary>
    DatabaseInstanceDeleted,

    /// <summary>
    /// A user asked for a database restore (F22); <c>Success</c> is the agent's acceptance, false for a refusal (wrong
    /// TOTP code, typed name, agent busy or offline). <c>Details.restoreId</c>, <c>sourceInstanceId</c>, <c>database</c>,
    /// <c>snapshot</c>, <c>targetInstanceId</c>, <c>targetDatabase</c>, <c>overwrite</c>, <c>result</c> or <c>reason</c>.
    /// </summary>
    DatabaseRestoreRequested,

    /// <summary>A database restore ended on the agent. <c>Details.restoreId</c>, <c>status</c>; <c>Success</c> for a success.</summary>
    DatabaseRestoreFinished,

    /// <summary>An agent asked for a restore's secrets (granted, or refused with <c>Details.reason</c>). <c>Details.restoreId</c>.</summary>
    RestoreSecretsIssued,

    /// <summary>A user asked to cancel a database restore; <c>Success</c> is the agent's acknowledgement. <c>Details.restoreId</c>, <c>Details.result</c>.</summary>
    DatabaseRestoreCancelRequested,

    /// <summary>
    /// The agent answered a request for one directory of a snapshot (07a-1, F21), metadata only; <c>Success</c> false
    /// for a refusal. <c>Target</c>: the path in the snapshot. <c>Details.jobId</c>, <c>Details.snapshotId</c>,
    /// <c>Details.path</c>, <c>Details.status</c>. Aggregated like <see cref="AgentDirectoryBrowsed"/>: one entry per
    /// minute for the same user, job, snapshot, path and outcome.
    /// </summary>
    SnapshotBrowsed,

    /// <summary>
    /// The agent answered a comparison of two snapshots (07a-1, F24); <c>Success</c> false for a refusal.
    /// <c>Details.jobId</c>, <c>Details.from</c>, <c>Details.to</c>, <c>Details.status</c>.
    /// </summary>
    SnapshotsCompared,

    /// <summary>
    /// A user asked for a file restore (07a-2, F21, F25); <c>Success</c> is the target agent's acceptance, false for a
    /// refusal (wrong TOTP code, agent busy, offline or without restoreDirectory). <c>Details.restoreId</c>,
    /// <c>jobId</c>, <c>snapshot</c>, <c>sourceAgentId</c>, <c>targetAgentId</c>, <c>crossAgent</c>, <c>pathCount</c>,
    /// <c>result</c> or <c>reason</c>. The paths themselves are not copied: they stay with the restore.
    /// </summary>
    FileRestoreRequested,

    /// <summary>
    /// A file restore ended on the target agent. <c>Details.restoreId</c>, <c>jobId</c>, <c>sourceAgentId</c>,
    /// <c>crossAgent</c>, <c>status</c>; <c>Target</c>: the restore folder. <c>Success</c> for a success.
    /// </summary>
    FileRestoreFinished,

    /// <summary>A user asked to cancel a file restore; <c>Success</c> is the agent's acknowledgement. <c>Details.restoreId</c>, <c>Details.result</c>.</summary>
    FileRestoreCancelRequested,

    /// <summary>
    /// An integrity check was asked (07b, F20): by a user (<c>UserId</c>) or by the maintenance pass (none);
    /// <c>Success</c> is the agent's acceptance. <c>Details.checkId</c>, <c>repositoryId</c>, <c>jobId</c>,
    /// <c>readDataPercent</c>, <c>trigger</c>, <c>result</c>.
    /// </summary>
    IntegrityCheckRequested,

    /// <summary>
    /// An integrity check ended. <c>Success</c> false when the repository is damaged or the check could not run.
    /// <c>Details.checkId</c>, <c>repositoryId</c>, <c>status</c>, <c>damaged</c>, <c>errorCount</c>.
    /// </summary>
    IntegrityCheckFinished,

    /// <summary>A user changed how a repository is checked (07b, F20). <c>Details.repositoryId</c> and the new values.</summary>
    IntegritySettingsChanged,

    /// <summary>
    /// A restore test was asked (07b, F23), by a user or by the maintenance pass; <c>Success</c> is the agent's
    /// acceptance. <c>Details.testId</c>, <c>jobId</c>, <c>sampleSize</c>, <c>trigger</c>, <c>result</c>.
    /// </summary>
    RestoreTestRequested,

    /// <summary>
    /// A restore test ended. <c>Success</c> false when it did not pass or could not run. <c>Details.testId</c>,
    /// <c>jobId</c>, <c>status</c>, <c>passed</c>, <c>files</c>.
    /// </summary>
    RestoreTestFinished,

    /// <summary>A user changed how a job's restores are tested (07b, F23). <c>Details.jobId</c> and the new values.</summary>
    RestoreTestSettingsChanged,

    /// <summary>A user asked to cancel an integrity check or a restore test; <c>Success</c> is the agent's acknowledgement. <c>Details.operationId</c>, <c>kind</c>, <c>result</c>.</summary>
    MaintenanceCancelRequested,

    /// <summary>
    /// A user asked to delete snapshots of a job (07b, F26, S15), with a TOTP code; <c>Success</c> false for a refusal
    /// (wrong code, snapshot too young or unknown). <c>Details.deletionId</c>, <c>jobId</c>, <c>snapshots</c> (the
    /// ids), <c>effectiveAt</c>, or <c>reason</c>.
    /// </summary>
    SnapshotDeletionRequested,

    /// <summary>A user cancelled a deletion during its grace period. <c>Details.deletionId</c>, <c>jobId</c>.</summary>
    SnapshotDeletionCancelled,

    /// <summary>
    /// A deletion went to the agent once its grace period was over (<c>Success</c>: accepted), or ended
    /// (<see cref="SnapshotDeletionFinished"/>). <c>Details.deletionId</c>, <c>jobId</c>, <c>result</c>.
    /// </summary>
    SnapshotDeletionSent,

    /// <summary>A deletion ended on the agent. <c>Success</c> for a success. <c>Details.deletionId</c>, <c>jobId</c>, <c>status</c>.</summary>
    SnapshotDeletionFinished,

    /// <summary>
    /// A user changed the deletion protection of the tenant (07b, F26, S15), with a TOTP code; <c>Success</c> false for
    /// a refusal. <c>Details.minimumRetentionDays</c>, <c>deletionGraceHours</c>, <c>unlock</c> (true when below the
    /// defaults), or <c>reason</c>.
    /// </summary>
    ProtectionSettingsChanged,

    /// <summary>An administrator created a notification channel (phase 08). <c>Details.channelId</c>, <c>type</c>; never the URL nor the token.</summary>
    NotificationChannelCreated,

    /// <summary>An administrator changed a channel. <c>Details.channelId</c>, <c>type</c>, <c>secretsChanged</c>.</summary>
    NotificationChannelUpdated,

    /// <summary>An administrator deleted a channel. <c>Details.channelId</c>, <c>type</c>.</summary>
    NotificationChannelDeleted,

    /// <summary>An administrator sent a test on a channel; <c>Success</c> when it went through. <c>Details.channelId</c>, <c>code</c>.</summary>
    NotificationChannelTested,

    /// <summary>An administrator created a notification rule. <c>Details.ruleId</c>, <c>event</c>, <c>channelId</c>.</summary>
    NotificationRuleCreated,

    /// <summary>An administrator changed a rule. <c>Details.ruleId</c>, <c>event</c>, <c>channelId</c>, <c>enabled</c>.</summary>
    NotificationRuleUpdated,

    /// <summary>An administrator deleted a rule. <c>Details.ruleId</c>, <c>event</c>.</summary>
    NotificationRuleDeleted,

    /// <summary>An administrator saved a custom notification template (W03). <c>Details.event</c>, <c>locale</c>, <c>kind</c>; never its source.</summary>
    NotificationTemplateUpdated,

    /// <summary>An administrator reset a notification template to the default one. <c>Details.event</c>, <c>locale</c>, <c>kind</c>.</summary>
    NotificationTemplateReset,

    /// <summary>An administrator changed the notification settings (F33, F35). <c>Details.reportDay</c>, <c>reportHour</c>, <c>reportTimeZone</c>, <c>anomalyFactor</c>.</summary>
    NotificationSettingsUpdated,

    /// <summary>An administrator asked for the weekly report now (F33). <c>Details.queued</c>: the notifications queued.</summary>
    WeeklyReportRequested,

    /// <summary>An administrator created a job template (F40). <c>Target</c>: its name. <c>Details.templateId</c>.</summary>
    JobTemplateCreated,

    /// <summary>An administrator changed a job template. <c>Target</c>: its name. <c>Details.templateId</c>.</summary>
    JobTemplateUpdated,

    /// <summary>An administrator deleted a job template. <c>Target</c>: its name. <c>Details.templateId</c>.</summary>
    JobTemplateDeleted,

    /// <summary>An administrator applied a template to agents. <c>Target</c>: the template name. <c>Details.templateId</c>, <c>agents</c>, <c>jobs</c>.</summary>
    JobTemplateApplied,

    /// <summary>
    /// An administrator exported the configuration (F45), or was refused. <c>Details.includesSecrets</c>, the number of
    /// entries of each kind, or <c>reason</c>; never the passphrase nor any content.
    /// </summary>
    ConfigurationExported,

    /// <summary>An administrator previewed an import. <c>Details.mode</c>, the counts of the differences, or <c>reason</c>.</summary>
    ConfigurationImportPreviewed,

    /// <summary>
    /// An administrator imported a configuration, or was refused (nothing written). <c>Details.mode</c>,
    /// <c>includesSecrets</c>, the counts of the differences, or <c>reason</c>.
    /// </summary>
    ConfigurationImported,

    /// <summary>
    /// An administrator uploaded a signed agent package (10b-2, F41), or was refused. <c>Target</c>: the version.
    /// <c>Details.packageId</c>, <c>product</c>, <c>rid</c>, <c>sha256</c>, <c>sizeBytes</c>, or <c>reason</c>.
    /// </summary>
    AgentUpdatePackageUploaded,

    /// <summary>An administrator deleted an agent package. <c>Target</c>: the version. <c>Details.packageId</c>, <c>rid</c>.</summary>
    AgentUpdatePackageDeleted,

    /// <summary>
    /// An administrator asked an agent to update (re-authenticated by TOTP), or was refused. <c>Target</c>: the target
    /// version. <c>Details.updateId</c>, <c>packageId</c>, <c>fromVersion</c>, or <c>reason</c>.
    /// </summary>
    AgentUpdateRequested,

    /// <summary>
    /// An agent update ended (succeeded, rolled back, rejected, failed). <c>Target</c>: the target version.
    /// <c>Details.updateId</c>, <c>fromVersion</c>, <c>toVersion</c>, <c>status</c>, <c>reason</c>.
    /// </summary>
    AgentUpdateFinished,
    /// <summary>
    /// An administrator asked for the update of several agents by waves (10b-3, F41; TOTP), or was refused.
    /// <c>Target</c>: the target version. <c>Details.rolloutId</c>, <c>packageId</c>, <c>agents</c>, <c>skipped</c>,
    /// <c>waveSize</c>, <c>pilotFirst</c>, <c>haltOnFailure</c>, <c>groupId</c>, or <c>reason</c>. Never the code.
    /// </summary>
    AgentUpdateRolloutRequested,

    /// <summary>
    /// A rollout ended on its own (completed, or halted by a failed update). Success: no update failed.
    /// <c>Target</c>: the target version. <c>Details.rolloutId</c>, <c>status</c>, <c>reason</c>, <c>succeeded</c>, <c>failed</c>, <c>skipped</c>.
    /// </summary>
    AgentUpdateRolloutFinished,

    /// <summary>An administrator cancelled a rollout. <c>Target</c>: the target version. <c>Details.rolloutId</c>, <c>skipped</c>.</summary>
    AgentUpdateRolloutCancelled,

    /// <summary>
    /// A user added a passkey to their account (10c-1, TOTP), or was refused. <c>Target</c>: the user name.
    /// <c>Details.name</c>, or <c>reason</c>. Never the code, never key material.
    /// </summary>
    PasskeyAdded,

    /// <summary>A user removed a passkey (TOTP), or was refused. <c>Target</c>: the user name. <c>Details.name</c>, or <c>reason</c>.</summary>
    PasskeyRemoved,

    /// <summary>
    /// An administrator created an account (10c-2, TOTP), or was refused. <c>Target</c>: the new user name.
    /// <c>Details.userId</c>, <c>role</c>, or <c>reason</c>. Never the activation link nor the code.
    /// </summary>
    UserInvited,

    /// <summary>
    /// Someone opened an activation link and chose the password of their account, or was refused (expired or unknown
    /// link). <c>Target</c>: the user name when known. <c>Details.reason</c> on refusal. Never the link nor the password.
    /// </summary>
    UserActivated,

    /// <summary>An administrator issued a new activation link to an account still waiting for one (TOTP). <c>Target</c>: the user name.</summary>
    UserActivationRenewed,

    /// <summary>An administrator changed the role of an account (TOTP). <c>Target</c>: the user name. <c>Details.userId</c>, <c>from</c>, <c>to</c>, or <c>reason</c>.</summary>
    UserRoleChanged,

    /// <summary>An administrator disabled an account and ended its sessions (TOTP). <c>Target</c>: the user name. <c>Details.userId</c>, or <c>reason</c>.</summary>
    UserDisabled,

    /// <summary>An administrator enabled a disabled account again (TOTP). <c>Target</c>: the user name. <c>Details.userId</c>, or <c>reason</c>.</summary>
    UserEnabled,

    /// <summary>
    /// An administrator reset the second factor of an account (TOTP): authenticator key, recovery codes, passkeys and
    /// password removed, sessions ended, a new activation link issued. <c>Target</c>: the user name. <c>Details.userId</c>,
    /// <c>passkeys</c>, or <c>reason</c>.
    /// </summary>
    UserTwoFactorReset,
}
