# Lantern

Lantern is a local-first Windows desktop utility for sending files to other
Lantern installations on the same local network. It keeps a persistent registry
of the devices you have met, records every transfer in a local SQLite database
and turns that history into statistics and exportable reports.

- **No cloud, no accounts, no hosted services.** Everything runs on your LAN
  and your machine.
- **Every incoming transfer requires explicit approval.** Nothing is written to
  disk before you accept a request.
- **Persistent device registry.** Devices stay known even when they are offline.
- **Durable transfer history.** Transfers, per-file results and an event
  timeline survive restarts.
- **Reports.** Summary, device activity, file-type distribution, time series and
  failed-transfer reports with CSV export.

Lantern is a Windows Forms application written in C# for .NET 10.

---

## Contents

- [Feature overview](#feature-overview)
- [Screens](#screens)
- [Architecture](#architecture)
- [Database](#database)
- [Transfer protocol and file streaming](#transfer-protocol-and-file-streaming)
- [Transfer lifecycle](#transfer-lifecycle)
- [Device persistence behavior](#device-persistence-behavior)
- [Security model and limitations](#security-model-and-limitations)
- [Running the application](#running-the-application)
- [Running the tests](#running-the-tests)
- [Performance measurements](#performance-measurements)
- [Generating sample development data](#generating-sample-development-data)

---

## Feature overview

| Area | What Lantern does |
|---|---|
| Discovery | UDP broadcast on port 52845 announces and discovers Lantern installations; devices are shown online or offline |
| Devices | Saved registry in SQLite with favorites, aliases, search, sorting, details and per-device history; forgetting a device never deletes its transfer history |
| Transfers | TLS-encrypted, peer-verified TCP transfers with SHA-256 verification, progress, cancellation, retries and multi-file folders |
| History | Every transfer (incoming and outgoing, including rejected ones) is persisted with per-file status, hashes, local paths and a timeline of events |
| Reports | Database-backed statistics over any date range with CSV export |
| Settings | Receive folder, device name, TCP port, discovery toggle, theme, notifications, tray behavior, animations |

## Screens

The main window is a simple tab shell (restrained desktop layout, no dashboard
decoration):

1. **Devices** — nearby (online) and saved (offline) devices, search, sort,
   favorites, rename, forget, add by IP, pairing and device details with
   statistics and per-device history.
2. **Send** — pick files or a folder, review the list and sizes, choose an
   online recipient, send, watch progress.
3. **Receive** — incoming requests (which always require approval), receive
   progress, and the configured destination folder.
4. **Activity** — live transfers with progress, cancel and details.
5. **History** — the complete SQLite-backed history with search, status and
   direction filters, date range, sorting, paging, details (files, hashes,
   event timeline), retry, open folder, delete and clear.
6. **Reports** — date-ranged summary statistics, most active devices, file-type
   distribution, daily/weekly/monthly volume, failed transfers, each with CSV
   export.
7. **Settings** — identity, receive folder, port, discovery, notifications,
   tray, start with Windows, animations, theme, pairing, diagnostics.

Meaningful animations only: new or changed device rows and transfer rows flash
briefly, finished transfers flash green/red, deleted rows fade out. All
animations can be disabled in Settings; the interface is fully usable without
them.

## Architecture

```text
Lantern/            Windows Forms UI (tabs, dialogs, theming, animations)
Lantern.Core/       Application, networking, transfers, data, configuration
Lantern.Tests/      xUnit test suite
Lantern.UiTests/    UI workflow tests on a real STA message loop
Lantern.Harness/    Console harness: manual networking, seeding, benchmarks
```

Inside `Lantern.Core`:

```text
Application/        LanternApplication: composition, lifecycle, retry logic
Configuration/      JSON settings, legacy JSON history, diagnostics log
Data/               EF Core: LanternDbContext, factory, initializer, migrations
Data/Entities/      DeviceEntity, TransferEntity, TransferFileEntity, TransferEventEntity
Data/Configurations/ EF table and index configuration
Data/Services/      DeviceRegistry, DevicePersistenceService, TransferHistoryService,
                    ReportService, CsvExport
Models/             Device, LocalDevice, Transfer, TransferFile, statuses, progress
Networking/         TCP server/client, framed protocol, JSON serializer
Networking/Discovery/ UDP device discovery
Security/           Peer certificate identity, trust store
Transfers/          TransferManager, FileSender, FileReceiver, selection, limits
```

Design rules kept throughout:

- Networking never touches UI classes; UI observes events and marshals to the
  UI thread.
- Database work runs through short-lived contexts from
  `IDbContextFactory<LanternDbContext>`; the UI never holds a context.
- Persistence services use single-consumer background queues so network event
  threads only enqueue immutable snapshots.
- Protocol messages and database entities are separate types; EF entities never
  cross the wire.
- Async I/O for network and database operations.

## Database

SQLite via Entity Framework Core 10 (`Microsoft.EntityFrameworkCore.Sqlite`,
compatible package line), stored at:

```text
%LOCALAPPDATA%\Lantern\lantern.db
```

Custom data directories (portable setups, tests, harness) keep the database
beside their settings. The database is created and migrated automatically at
startup; an existing database is never recreated. Startup marks transfers that
were still pending or in progress as `Failed` with a `TransferInterrupted`
event.

### Schema

```mermaid
erDiagram
    Devices ||--o{ Transfers : "RemoteDeviceId (SetNull)"
    Transfers ||--|{ TransferFiles : "cascade"
    Transfers ||--o{ TransferEvents : "cascade"
    Transfers o|--o| Transfers : "RetryOfTransferId (SetNull)"

    Devices {
        guid Id PK
        string AdvertisedName
        string CustomName
        string LastKnownIpAddress
        int LastKnownPort
        datetime FirstSeenAtUtc
        datetime LastSeenAtUtc
        bool IsFavorite
        bool IsManuallyAdded
        datetime CreatedAtUtc
        datetime UpdatedAtUtc
    }
    Transfers {
        guid Id PK
        guid RemoteDeviceId FK "nullable; SetNull on device delete"
        string RemoteDeviceName "name snapshot"
        string RemoteDeviceIp
        int Direction "0 incoming / 1 outgoing"
        int Status
        guid RetryOfTransferId FK "nullable self reference"
        datetime CreatedAtUtc
        datetime StartedAtUtc
        datetime CompletedAtUtc
        long TotalBytes
        long TransferredBytes
        string ErrorMessage
        string DestinationDirectory
    }
    TransferFiles {
        int Id PK
        guid TransferId FK
        string FileName "relative path only"
        long FileSize
        string FileHash "SHA-256"
        string LocalPath "this installation only"
        long TransferredBytes
        int Status
    }
    TransferEvents {
        int Id PK
        guid TransferId FK
        int EventType
        datetime OccurredAtUtc
        string Description
    }
}
```

Delete behaviors:

- Deleting a **history record** cascades to its files and events (explicit user
  action; physical files on disk are never touched).
- **Forgetting a device** sets `RemoteDeviceId` to null on its historical
  transfers (SetNull); the records and the device-name snapshot remain readable.
- `RetryOfTransferId` is a self-reference (SetNull) linking a retry to the
  failed transfer it repeats.

Indexes: `Transfers (CreatedAtUtc)`, `(Status)`, `(Direction)`,
`(RemoteDeviceId)`, `(RetryOfTransferId)`; `TransferFiles (TransferId)`,
`(FileName)`; `TransferEvents (TransferId)`, `(OccurredAtUtc)`;
`Devices (IsFavorite)`, `(LastSeenAtUtc)`.

All timestamps are stored in UTC. WAL mode and foreign keys are enabled in the
connection string configuration.

### Migrations

Migrations live in `Lantern.Core/Data/Migrations` and are applied by
`DatabaseInitializer.InitializeAsync` during `LanternApplication.StartAsync`.
To add one after changing entities or configuration:

```powershell
dotnet ef migrations add <Name> --project Lantern.Core --startup-project Lantern.Core --output-dir Data\Migrations
```

### Legacy or incompatible databases

If a database file was created by an older Lantern build whose schema does not
match any current migration, startup handles it without losing data:

- If the legacy database is **empty** (no rows in any table), it is rebuilt
  with the current schema automatically.
- If it **contains data**, startup refuses to touch it and shows a message
  naming the file, so you can move or rename it (for example to
  `lantern-old.db`) — nothing is deleted silently.

## Transfer protocol and file streaming

The TCP protocol is length-prefixed JSON control messages (`Connection` +
`FramedMessageChannel` + `ProtocolSerializer`). The handshake (`Hello`) carries
the sender's stable device ID and protocol version; mismatches fail the
connection with an `Error` message. Control messages cover transfer requests,
acceptance, rejection, cancellation, per-file completion and acknowledgements,
plus error reporting.

File contents are not JSON. After acceptance the sender streams each file in
bounded, explicitly framed chunks on the same TLS connection; boundaries are
unambiguous, concurrent writes are serialized, and each file ends with its
SHA-256 hash, which the receiver verifies before publishing. Files are written
to temporary `.part` files and renamed only after verification, so an
interrupted transfer never exposes a partial file as complete. Zero-byte files,
large files and cancellation are all exercised by the test suite.

Progress is surfaced by the networking layer as immutable event arguments
(bytes, current file, speed, estimate); the UI throttles rendering to a timer.

## Transfer lifecycle

```text
Pending → Connecting → WaitingForAcceptance → Transferring → Completed
                                              ↘ Rejected
                                              ↘ Failed
                                              ↘ Cancelled
```

- **Outgoing:** user selects files → transfer record created → request sent →
  recipient approves → files stream and verify → completion acknowledged.
  The sender never reports success before the receiver confirms the files were
  written and verified.
- **Incoming:** request arrives (metadata only, no local paths) → persistent
  record created → explicit approval prompt → accepted files are written to a
  fresh `Lantern-<id>` folder inside the receive directory → SHA-256 verified →
  completion event.
- **Failure handling:** connection loss, missing sources, hash mismatch, write
  errors and cancellation all end in the matching terminal state with an event.
- **Retry:** failed outgoing transfers can be retried from the History screen
  when the original source files still exist and are unchanged; the new
  transfer links to the old record via `RetryOfTransferId`.

## Device persistence behavior

`DeviceDiscovery` keeps live presence in memory (3-second announcements,
15-second offline timeout). `DevicePersistenceService` subscribes to discovery
events and pushes observations into a background queue that upserts the SQLite
registry:

- First observation inserts; later observations update name, address, port and
  last-seen timestamp.
- Last-seen is throttled (heartbeats do not write a row every 3 seconds);
  metadata changes always persist immediately.
- Marking a device offline does not move its last-seen timestamp.
- Offline devices remain in the database and reappear in the UI when
  rediscovered.
- The database never decides online status; presence always comes from the live
  discovery snapshot.
- Favorites, aliases and manual (add-by-IP) entries are user data and are never
  overwritten by discovery.

## Security model and limitations

- Peers identify themselves with a self-signed certificate tied to the stable
  device ID; transfers are TLS-encrypted. Trust is established by pairing:
  both sides enter the other's device ID and verify the SHA-256 fingerprint.
- **A saved or favorite device is not an authenticated device.** Saving is a
  convenience; only an explicit pairing makes handshakes succeed, and every
  incoming transfer still requires approval.
- Discovery names are self-reported; the UI shows pairing status separately.
- Filenames from the network are treated as untrusted: sanitized, stripped of
  absolute paths, with path-traversal attempts rejected, collisions resolved
  without overwriting, and size/count limits enforced.
- No local filesystem paths are transmitted; the database stores file contents
  only as files on disk, never inside SQLite.
- Diagnostic logs never contain secrets or file contents.

Known transport limitation: the trust store binds a device ID to a fingerprint
that the user confirms manually; there is no PKI or automatic revocation beyond
revoking a peer in the Paired-devices dialog.

## Running the application

```powershell
dotnet build .\Lantern.sln
dotnet run --project .\Lantern
```

Or run the packaged executable from `Lantern/bin/Release/net10.0-windows/`.
First start creates the database and starts the TCP listener and discovery.

To move files between two PCs, open Lantern on both, pair the devices once
(from the Devices screen), select files and send.

## Running the tests

```powershell
dotnet test .\Lantern.sln
```

The suite includes database tests (real SQLite in-memory with an open
connection, relational constraints and migrations), device-registry tests,
history-service tests, report and CSV tests, protocol and networking tests,
loopback transfer integration tests, persisted-history end-to-end tests and UI
workflow tests on a real STA thread.

## Performance measurements

A reproducible benchmark writes synthetic records into a throwaway database in
the temp directory (never your real one) and measures typical operations with
`Stopwatch`:

```powershell
dotnet run --project .\Lantern.Harness -- dbperf 1000
dotnet run --project .\Lantern.Harness -- dbperf 10000
```

Measured on a development machine (Windows, SSD, release build of the data
layer), averages over 5 iterations after a warm-up pass:

| Operation | 100 transfers | 10 000 transfers |
|---|---|---|
| Initial history load (first 100 rows) | ~5 ms | ~8 ms |
| Search by filename substring | ~2 ms | ~300 ms |
| Filter by status (Completed) | ~3 ms | ~16 ms |
| Filter by date (last 30 days) | ~1.5 ms | ~10 ms |
| Sort by size (first 100) | ~4.5 ms | ~18 ms |
| Transfer summary report | ~1.5 ms | ~60 ms |
| Device activity report | ~1 ms | ~24 ms |
| File type aggregation | ~1.5 ms | ~87 ms |
| Daily volume aggregation | ~1 ms | ~38 ms |
| Transfer insert (10 files + 12 events) | ~5 ms | ~3 ms |
| Transfer metadata update | ~1.7 ms | ~2 ms |

Notes on the numbers:

- Filename substring search (`LIKE '%…%'` over 30 000 file rows) dominates;
  SQLite cannot use a b-tree index for contains-style matches. Exact-prefix
  searches and other filters stay fast through the indexes listed above.
- Aggregations pull only the minimal columns and filter in SQL before
  grouping; the summary's duration/speed average is computed over the small
  completed-transfer projection because SQLite cannot translate the timespan
  arithmetic.
- Seeding 10 000 transfers with ~30 000 file rows and ~36 000 events takes
  about 10–12 s in batches of 500.

## Generating sample development data

```powershell
dotnet run --project .\Lantern.Harness -- seed <data-directory> <transfer-count>
```

For example:

```powershell
dotnet run --project .\Lantern.Harness -- seed "$env:TEMP\lantern-demo" 500
```

This writes synthetic devices, transfers, files and events (realistic status
mix, extensions, retry links) into that data directory's own database. It never
touches `%LOCALAPPDATA%\Lantern` unless you explicitly pass that directory.
Run the application against the same directory with
`Lantern.Harness`'s `history`/`diagnostics` commands, or set up a portable
settings directory to inspect it in the UI.
