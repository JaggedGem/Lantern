namespace Lantern.Data.Entities;

/// <summary>A saved Lantern installation, persisted independently of live discovery presence.</summary>
public sealed class DeviceEntity
{
    /// <summary>The stable device GUID advertised over discovery/TCP. Primary key.</summary>
    public Guid Id { get; set; }

    /// <summary>Device name as last advertised by the peer itself.</summary>
    public string AdvertisedName { get; set; } = string.Empty;

    /// <summary>Optional user-defined display name; never overwritten by discovery.</summary>
    public string? CustomName { get; set; }

    /// <summary>Most recently observed IPv4 address.</summary>
    public string LastKnownIpAddress { get; set; } = string.Empty;

    /// <summary>Most recently observed TCP listening port.</summary>
    public int LastKnownPort { get; set; }

    /// <summary>First observation of this device, UTC.</summary>
    public DateTime FirstSeenAtUtc { get; set; }

    /// <summary>Last meaningful observation (metadata change or throttled heartbeat), UTC.</summary>
    public DateTime LastSeenAtUtc { get; set; }

    /// <summary>Presentational preference only; does not imply trust or authentication.</summary>
    public bool IsFavorite { get; set; }

    /// <summary>True when the entry was created by the user (add-by-IP) rather than discovery.</summary>
    public bool IsManuallyAdded { get; set; }

    /// <summary>Record creation timestamp, UTC.</summary>
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>Timestamp of the last persisted metadata change, UTC.</summary>
    public DateTime UpdatedAtUtc { get; set; }

    public ICollection<TransferEntity> Transfers { get; set; } = new List<TransferEntity>();

    /// <summary>CustomName when set, otherwise AdvertisedName.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(CustomName) ? AdvertisedName : CustomName;
}
