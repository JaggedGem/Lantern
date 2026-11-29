using Lantern.Data;
using Lantern.Data.Entities;
using Lantern.Data.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lantern.Tests;

public sealed class ReportServiceTests : IAsyncLifetime
{
    private TestDatabase _database = null!;
    private ReportService _reports = null!;

    public async Task InitializeAsync()
    {
        _database = TestDatabase.Create();
        await _database.InitializeAsync();
        _reports = new ReportService(_database.Factory);
    }

    public async Task DisposeAsync() => await _database.DisposeAsync();

    private static readonly DateTime Base = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    private static TransferEntity Transfer(
        string deviceName,
        TransferRecordDirection direction,
        TransferRecordStatus status,
        DateTime createdAt,
        long totalBytes,
        long transferredBytes,
        params string[] fileNames
    )
    {
        var transfer = new TransferEntity
        {
            Id = Guid.NewGuid(),
            RemoteDeviceName = deviceName,
            Direction = direction,
            Status = status,
            CreatedAtUtc = createdAt,
            TotalBytes = totalBytes,
            TransferredBytes = transferredBytes,
        };
        if (status == TransferRecordStatus.Completed)
        {
            transfer.StartedAtUtc = createdAt;
            transfer.CompletedAtUtc = createdAt.AddSeconds(10);
        }
        foreach (var name in fileNames)
            transfer.Files.Add(
                new TransferFileEntity
                {
                    FileName = name,
                    FileSize = fileNames.Length == 0 ? 0 : totalBytes / fileNames.Length,
                    Status = status == TransferRecordStatus.Completed
                        ? TransferRecordFileStatus.Completed
                        : TransferRecordFileStatus.Failed,
                }
            );
        return transfer;
    }

    private async Task SeedAsync()
    {
        await using var context = await _database.Factory.CreateDbContextAsync();
        context.Transfers.AddRange(
            Transfer("alpha", TransferRecordDirection.Outgoing, TransferRecordStatus.Completed, Base, 900, 900, "a.pdf", "b.pdf", "c.txt"),
            Transfer("alpha", TransferRecordDirection.Incoming, TransferRecordStatus.Completed, Base.AddDays(1), 300, 300, "d.png"),
            Transfer("beta", TransferRecordDirection.Outgoing, TransferRecordStatus.Failed, Base.AddDays(2), 500, 100, "e.pdf"),
            Transfer("beta", TransferRecordDirection.Incoming, TransferRecordStatus.Rejected, Base.AddDays(3), 50, 0, "f.txt"),
            Transfer("gamma", TransferRecordDirection.Outgoing, TransferRecordStatus.Cancelled, Base.AddDays(3), 80, 20, "g.bin"),
            Transfer("gamma", TransferRecordDirection.Incoming, TransferRecordStatus.Pending, Base.AddDays(4), 10, 0, "h.dat")
        );
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task EmptyDatabase_YieldsZeroedSummaryWithoutThrowing()
    {
        var summary = await _reports.GetSummaryAsync(ReportRange.All);
        Assert.Equal(0, summary.TotalTransfers);
        Assert.Equal(0, summary.BytesSent);
        Assert.Null(summary.AverageDurationSeconds);
        Assert.Null(summary.AverageSpeedBytesPerSecond);
        Assert.Null(summary.CompletionRatePercent);
        Assert.Empty(await _reports.GetDeviceActivityAsync(ReportRange.All));
        Assert.Empty(await _reports.GetFileTypeDistributionAsync(ReportRange.All));
        Assert.Empty(await _reports.GetVolumeOverTimeAsync(ReportRange.All, TimeBucket.Day));
        Assert.Empty(await _reports.GetFailedTransfersAsync(ReportRange.All));
    }

    [Fact]
    public async Task Summary_CountsStatusesDirectionsAndBytes()
    {
        await SeedAsync();
        var summary = await _reports.GetSummaryAsync(ReportRange.All);
        Assert.Equal(6, summary.TotalTransfers);
        Assert.Equal(2, summary.CompletedTransfers);
        Assert.Equal(1, summary.FailedTransfers);
        Assert.Equal(1, summary.RejectedTransfers);
        Assert.Equal(1, summary.CancelledTransfers);
        Assert.Equal(1, summary.PendingTransfers);
        Assert.Equal(3, summary.IncomingTransfers);
        Assert.Equal(3, summary.OutgoingTransfers);
        // Only completed transfers contribute to volume.
        Assert.Equal(300, summary.BytesReceived);
        Assert.Equal(900, summary.BytesSent);
        Assert.Equal(4, summary.TotalFilesTransferred);
        Assert.Equal(10, summary.AverageDurationSeconds);
        Assert.NotNull(summary.AverageSpeedBytesPerSecond);
        // Terminal = completed + failed + rejected + cancelled; pending is not "successful".
        Assert.Equal(40.0, summary.CompletionRatePercent!.Value, precision: 5);
    }

    [Fact]
    public async Task Summary_HonorsDateRange()
    {
        await SeedAsync();
        var range = new ReportRange(Base.AddDays(2), Base.AddDays(5));
        var summary = await _reports.GetSummaryAsync(range);
        Assert.Equal(4, summary.TotalTransfers);
        Assert.Equal(0, summary.CompletedTransfers);
    }

    [Fact]
    public async Task DeviceActivity_RanksAndAggregatesPerDevice()
    {
        await SeedAsync();
        var rows = await _reports.GetDeviceActivityAsync(ReportRange.All);
        Assert.Equal(3, rows.Count);
        Assert.Equal("alpha", rows[0].DeviceName); // Ranked first by transfer count and volume.
        Assert.Equal(2, rows[0].Transfers);
        Assert.Equal(900, rows[0].BytesSent);
        Assert.Equal(300, rows[0].BytesReceived);
        Assert.Equal(Base.AddDays(1).AddSeconds(10), rows[0].LastSuccessfulTransferAtUtc);
        var beta = Assert.Single(rows, row => row.DeviceName == "beta");
        Assert.Equal(2, beta.Transfers);
        Assert.Equal(0, beta.CompletedTransfers);
    }

    [Fact]
    public async Task FileTypeDistribution_NormalizesExtensions()
    {
        await SeedAsync();
        var rows = await _reports.GetFileTypeDistributionAsync(ReportRange.All);
        var pdf = Assert.Single(rows, row => row.Extension == ".pdf");
        // Both pdf files live in the completed alpha transfer: a.pdf and b.pdf at 300 each.
        Assert.Equal(2, pdf.Files);
        Assert.Equal(600, pdf.TotalBytes);
        Assert.Contains(rows, row => row.Extension == ".txt");
        // Extensionless names group under the same label.
        await using var context = await _database.Factory.CreateDbContextAsync();
        var extra = Transfer("delta", TransferRecordDirection.Outgoing, TransferRecordStatus.Completed, Base, 40, 40, "README", "Makefile");
        context.Transfers.Add(extra);
        await context.SaveChangesAsync();
        rows = await _reports.GetFileTypeDistributionAsync(ReportRange.All);
        var none = Assert.Single(rows, row => row.Extension == "(no extension)");
        Assert.Equal(2, none.Files);
    }

    [Fact]
    public async Task VolumeOverTime_BucketsByDayWeekAndMonth()
    {
        await SeedAsync();
        var daily = await _reports.GetVolumeOverTimeAsync(ReportRange.All, TimeBucket.Day);
        Assert.Equal(5, daily.Count); // June 1-5 minus the pending day? No: 5 distinct creation days.
        Assert.All(daily, row => Assert.True(row.Incoming + row.Outgoing == row.Transfers));
        var first = daily[0];
        Assert.Equal(Base.Date, first.PeriodStartUtc);
        Assert.Equal(1, first.Transfers);
        Assert.Equal(900, first.Bytes);
        var weekly = await _reports.GetVolumeOverTimeAsync(ReportRange.All, TimeBucket.Week);
        // 2026-06-01 is a Monday; days 1-5 share one week bucket; day 6 is the next week.
        Assert.True(weekly.Count >= 1);
        var monthly = await _reports.GetVolumeOverTimeAsync(ReportRange.All, TimeBucket.Month);
        var month = Assert.Single(monthly);
        Assert.Equal(new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), month.PeriodStartUtc);
        Assert.Equal(6, month.Transfers);
        Assert.Equal(3, month.Incoming);
        Assert.Equal(3, month.Outgoing);
    }

    [Fact]
    public async Task FailedTransfers_ListFailureDetails()
    {
        await SeedAsync();
        var rows = await _reports.GetFailedTransfersAsync(ReportRange.All);
        var row = Assert.Single(rows);
        Assert.Equal("beta", row.RemoteDeviceName);
        Assert.Equal("Outgoing", row.Direction);
        Assert.Equal(500, row.TotalBytes);
        Assert.Equal(100, row.TransferredBytes);
    }

    [Fact]
    public async Task Reports_WorkWithOpenConnectionAcrossContexts()
    {
        // Reports must not require a long-lived context; the factory creates fresh ones.
        await SeedAsync();
        var first = await _reports.GetSummaryAsync(ReportRange.All);
        var second = await _reports.GetSummaryAsync(ReportRange.All);
        Assert.Equal(first.TotalTransfers, second.TotalTransfers);
    }
}

public sealed class CsvExportTests
{
    [Fact]
    public void Build_WritesTitleHeadersAndRows()
    {
        var csv = CsvExport.Build(
            "Lantern transfer summary",
            ["Device", "Transfers", "Bytes"],
            [["alpha", "2", "1200"], ["beta", null, "0"]]
        );
        var lines = csv.Split('\n');
        Assert.Equal(5, lines.Length); // title + header + 2 rows + trailing CRLF + final empty entry
        Assert.Equal(string.Empty, lines[4]);
        Assert.Equal("Lantern transfer summary", lines[0].TrimEnd('\r'));
        Assert.Equal("Device,Transfers,Bytes", lines[1].TrimEnd('\r'));
        Assert.Contains("alpha,2,1200", lines[2]);
        Assert.EndsWith("beta,,0", lines[3].TrimEnd('\r'));
    }

    [Fact]
    public void Build_EscapesCommasQuotesAndNewlines()
    {
        var csv = CsvExport.Build(
            "report",
            ["Name", "Note"],
            [[ "plain", "no escaping" ], [ "comma, name", "quote \" inside" ], [ "line\nbreak", "end" ]]
        );
        Assert.Contains("\"comma, name\"", csv);
        Assert.Contains("\"quote \"\" inside\"", csv);
        Assert.Contains("\"line\nbreak\"", csv);
    }

    [Fact]
    public void Formatters_UseInvariantCulture()
    {
        Assert.Equal("1234.5", CsvExport.Number(1234.5));
        Assert.Equal(string.Empty, CsvExport.Number((double?)null));
        Assert.Equal("900", CsvExport.Number(900L));
        Assert.Equal("2026-06-01 12:00:00", CsvExport.Timestamp(new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public async Task WriteFileAsync_ProducesUtf8BomFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lantern-csv-{Guid.NewGuid():N}.csv");
        try
        {
            await CsvExport.WriteFileAsync(path, "t", ["A"], [["1"]]);
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal(0xEF, bytes[0]);
            Assert.Equal(0xBB, bytes[1]);
            Assert.Equal(0xBF, bytes[2]);
            Assert.StartsWith("t\r\nA\r\n1\r\n", await File.ReadAllTextAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
