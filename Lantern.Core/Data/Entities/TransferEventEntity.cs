namespace Lantern.Data.Entities;

/// <summary>One timeline entry for a persisted transfer.</summary>
public sealed class TransferEventEntity
{
    public long Id { get; set; }

    public Guid TransferId { get; set; }

    public TransferEntity Transfer { get; set; } = null!;

    public TransferEventType EventType { get; set; }

    public DateTime OccurredAtUtc { get; set; }

    public string? Description { get; set; }
}
