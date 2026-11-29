namespace Lantern.Data.Entities;

/// <summary>One transfer operation between two Lantern installations.</summary>
public sealed class TransferEntity
{
    public Guid Id { get; set; }

    /// <summary>
    /// Saved-device link. Nullable so that forgetting a device preserves the history;
    /// the relationship is configured to set null on device deletion.
    /// </summary>
    public Guid? RemoteDeviceId { get; set; }

    public DeviceEntity? RemoteDevice { get; set; }

    /// <summary>Peer display name captured when the record was created, so history stays
    /// understandable after the peer is renamed or forgotten.</summary>
    public string RemoteDeviceName { get; set; } = string.Empty;

    /// <summary>Endpoint snapshot; never populated from remote-supplied local paths.</summary>
    public string? RemoteDeviceIp { get; set; }

    public TransferRecordDirection Direction { get; set; }

    public TransferRecordStatus Status { get; set; }

    /// <summary>Outgoing transfer that this record retries. Set-null on delete.</summary>
    public Guid? RetryOfTransferId { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime? StartedAtUtc { get; set; }

    public DateTime? CompletedAtUtc { get; set; }

    public long TotalBytes { get; set; }

    public long TransferredBytes { get; set; }

    public string? ErrorMessage { get; set; }

    /// <summary>Receive-side folder that holds the files of a completed incoming transfer.</summary>
    public string? DestinationDirectory { get; set; }

    public ICollection<TransferFileEntity> Files { get; set; } = new List<TransferFileEntity>();

    public ICollection<TransferEventEntity> Events { get; set; } = new List<TransferEventEntity>();
}
