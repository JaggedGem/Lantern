namespace Lantern.Data.Entities;

/// <summary>One file belonging to a persisted transfer. Contents are never stored here.</summary>
public sealed class TransferFileEntity
{
    public long Id { get; set; }

    public Guid TransferId { get; set; }

    public TransferEntity Transfer { get; set; } = null!;

    /// <summary>File name including its manifest-relative path as sent or received.</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>Leaf display name, derived from FileName.</summary>
    public string DisplayName => FileName is null ? string.Empty : Path.GetFileName(FileName.Replace('/', Path.DirectorySeparatorChar));

    public long FileSize { get; set; }

    /// <summary>SHA-256 of the transferred bytes, lowercase hex; null until known.</summary>
    public string? FileHash { get; set; }

    /// <summary>Local path relevant to this installation: source path when outgoing,
    /// saved path when incoming. Never transmitted to remote peers.</summary>
    public string? LocalPath { get; set; }

    public long TransferredBytes { get; set; }

    public TransferRecordFileStatus Status { get; set; }
}
