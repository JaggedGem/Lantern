namespace Lantern.Data.Entities;

public enum TransferRecordDirection
{
    Outgoing = 0,
    Incoming = 1,
}

/// <summary>
/// Persisted transfer status. "Accepted" exists for the window between an approval and
/// the start of data transfer; Pending covers creation through an unanswered request.
/// </summary>
public enum TransferRecordStatus
{
    Pending = 0,
    Accepted = 1,
    Rejected = 2,
    InProgress = 3,
    Completed = 4,
    Failed = 5,
    Cancelled = 6,
}

public enum TransferRecordFileStatus
{
    Pending = 0,
    InProgress = 1,
    Completed = 2,
    Failed = 3,
}

public enum TransferEventType
{
    TransferCreated = 0,
    TransferRequested = 1,
    TransferAccepted = 2,
    TransferRejected = 3,
    TransferStarted = 4,
    FileStarted = 5,
    FileCompleted = 6,
    TransferCancelled = 7,
    TransferFailed = 8,
    TransferCompleted = 9,
    TransferInterrupted = 10,
    TransferRetried = 11,
}
