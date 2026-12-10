namespace BackupHub.Domain.Destinations;

/// <summary>Where backups go. Stored as text; new types (F10) are added here, nothing else knows about Google Drive.</summary>
public enum DestinationType
{
    GoogleDrive,
}

public enum DestinationStatus
{
    /// <summary>Created with its OAuth client but no token yet: it cannot be used by a job.</summary>
    Pending,

    /// <summary>A token is stored.</summary>
    Connected,
}
