using Lantern.Data.Entities;

namespace Lantern.Data.Services;

public enum TransferHistorySort
{
    NewestFirst,
    OldestFirst,
    LargestFirst,
    SmallestFirst,
    DeviceName,
    Status,
}

/// <summary>Database-backed history query. Applied in SQL; the UI never loads the full history.</summary>
public sealed record TransferHistoryFilter(
    string? Search = null,
    TransferRecordDirection? Direction = null,
    TransferRecordStatus? Status = null,
    DateTime? FromUtc = null,
    DateTime? ToUtc = null,
    Guid? RemoteDeviceId = null,
    int Skip = 0,
    int Take = 100,
    TransferHistorySort Sort = TransferHistorySort.NewestFirst
)
{
    public static readonly int MaximumPageSize = 500;
}
