using Lantern.Models;

namespace Lantern.Transfers;

/// <summary>Per-file result surfaced after a file has been fully written or read and verified.</summary>
public sealed record TransferFileResult(Guid FileId, string Sha256, string? LocalPath)
{
    public static TransferFileResult Empty(Guid fileId) => new(fileId, string.Empty, null);
}

public sealed class TransferChangedEventArgs(
    Transfer transfer,
    Guid? currentFileId = null,
    string? destinationDirectory = null,
    string? remoteEndPoint = null,
    IReadOnlyList<TransferFileResult>? fileResults = null
) : EventArgs
{
    public Transfer Transfer { get; } = transfer;
    public Guid? CurrentFileId { get; } = currentFileId;
    public string? DestinationDirectory { get; } = destinationDirectory;

    /// <summary>Remote endpoint snapshot ("ip:port") when known; never a local path.</summary>
    public string? RemoteEndPoint { get; } = remoteEndPoint;

    /// <summary>Per-file verification results for the terminal update of a transfer.</summary>
    public IReadOnlyList<TransferFileResult>? FileResults { get; } = fileResults;
}
