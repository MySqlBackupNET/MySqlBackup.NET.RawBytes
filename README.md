# MySqlBackup.NET.RawBytes

A dependency-free C# library for MySQL backup and restore, built as a new foundation for the successor to [MySqlBackup.NET](https://github.com/MySqlBackupNET/MySqlBackup.Net).

It speaks the MySQL wire protocol directly. Exported row values stay as bytes: numbers pass through unchanged, text is escaped, and binary values become SQL hex literals. No ADO.NET driver, `DataTable`, or per-cell `DateTime`/decimal/string conversion.

## Origin & Why This Project Exists

This project was sparked directly by a discovery during the **[July 4, 2025 MySqlBackup.NET Performance Benchmark](https://github.com/MySqlBackupNET/MySqlBackup.Net/wiki/Benchmark-2025%E2%80%90Dec)**.

In that benchmark, adding parallel export processing to `MySqlBackup.NET` v2.6 significantly narrowed the gap with native `mysqldump.exe`, yet `MySqlBackup.NET` on `.NET Framework 4.8` remained slower than `mysqldump.exe`. Analyzing the bottleneck revealed why:

1. **The ADO.NET double-conversion tax:** MySQL already sends text-protocol row values over the wire as UTF-8 bytes (for example, `12345.67` or `2025-07-04 12:00:00`). An ADO.NET driver parses those bytes into intermediate `.NET` objects (`decimal`, `DateTime`, `string`, `byte[]`), allocating millions of short-lived objects and pressuring the GC.
2. **Converting right back to SQL text:** `MySqlBackup.NET` then had to format those `.NET` objects *back* into UTF-8 SQL literal strings to write the `.sql` dump file.

That observation led to the core idea recorded in the July 2025 report:

> *Bypass the intermediate `.NET` object conversion stage entirely. By referencing MySQL column metadata directly from the wire protocol, manipulate raw row bytes straight into SQL literals without ADO.NET or per-cell object allocations.*

`MySqlBackup.NET.RawBytes` is the realization of that idea.

### Significance (December 2026 Benchmark Proof)

Tested on the exact same 400,000-row, 46-column all-data-types InnoDB database (`db1`, ~567-670 MB `.sql`, MySQL 8.0.34 on RAM Disk, Intel Core i7-4770S, Middle 3 of 5 runs):

Report [2026-Dec-MySqlBackup.NET Benchmark](https://github.com/MySqlBackupNET/MySqlBackup.Net/wiki/Performance-Benchmark-(MySqlBackup.NET,-MySqlDump,-MySQL.EXE))

| Tool / Runtime | Middle 3 Avg | Throughput | vs `mysqldump.exe` |
|---|---:|---:|---:|
| **`MySqlBackup.NET.RawBytes` (.NET 10.0)** | **3.054 s** | **219.33 MB/s** | **3.13x faster** |
| **`MySqlBackup.NET.RawBytes` (.NET Framework 4.8)** | **3.286 s** | **203.83 MB/s** | **2.91x faster** |
| `MySqlBackup.NET` v2.7.1 (.NET 10.0) | 7.708 s | 73.76 MB/s | 1.24x faster |
| `mysqldump.exe` 8.0.34 | 9.571 s | 59.24 MB/s | 1.00x (baseline) |
| `MySqlBackup.NET` v2.7.1 (.NET Framework 4.8, Parallel) | 12.100 s | 46.98 MB/s | 1.26x slower |
| `MySqlBackup.NET` v2.7.1 (.NET Framework 4.8, Single Thread) | 17.540 s | 32.41 MB/s | 1.83x slower |

- **~3x faster than native `mysqldump.exe`** in pure managed C#, with zero native dependencies.
- **5.34x faster than `MySqlBackup.NET` v2.7.1 Single Thread on `.NET Framework 4.8`**, bringing `.NET Framework 4.8` (`3.286 s`) nearly level with `.NET 10.0` (`3.054 s`) by eliminating per-cell GC allocations.
- **100% verified data integrity:** Restoring a `RawBytes` dump into a clean database produced a `46 / 46` column byte-for-byte match and identical `CHECKSUM TABLE` hashes across all 400,000 rows (18.4 million cells, including `blob`, `json`, `bit`, `decimal`, `datetime`, and all spatial `geometry` types).

## Features

- Export to any writable `Stream`, including files, gzip, and network streams.
- Reusable row buffers, multi-packet rows, and bounded INSERT sizes.
- Preserve Unicode, NULLs, binary data, zero dates, and microsecond precision; export and restore timestamps in UTC.
- Export tables, generated-column definitions, invisible-column data, views, routines, triggers, and events.
- InnoDB consistent snapshots, session-setting restoration, and fail-fast restore.
- UTF-8 SQL import with `DELIMITER`, quoted values, and MySQL executable comments.
- TLS with certificate validation; native-password and caching-SHA2 authentication.

Targets **.NET Framework 4.8**, **.NET Standard 2.0**, and **.NET 8**. The library has no third-party runtime dependencies.

## Use

Build the solution and reference `src/MySqlBackup.RawBytes/MySqlBackup.RawBytes.csproj`.

```csharp
using System;
using System.IO;
using MySqlBackup.RawBytes;

using (var connection = MySqlConnection.Open(new ConnectionOptions
{
    Host = "db.example.com",
    User = "backup_user",
    Password = Environment.GetEnvironmentVariable("MYSQL_PASSWORD"),
    Database = "app"
}))
{
    using (var file = File.Create("app.sql"))
        new BackupEngine(connection).Export("app", file);
}
```

To restore, open a connection with the existing target database selected:

```csharp
using (var file = File.OpenRead("app.sql"))
    new RestoreEngine(connection).Restore(file);
```

Use `BackupOptions` for schema/data selection, object selection, row layout, and `MaxInsertBytes`. Set `Tables` to export only the named tables and their triggers; views are then included only if named. Wrap the output in `GZipStream` for compression.

## Build and test

```sh
dotnet build MySqlBackup.RawBytes.sln -c Release
dotnet run --project tests/MySqlBackup.RawBytes.Tests -c Release -f net8.0
```

The console suite asserts protocol framing, parsing, escaping, limits, and allocations. [Live integration tests](tests/README.md) verify exact restored values, schema objects, concurrent-write snapshots, TLS, and interoperability with `mysql` and `mysqldump`. Any failure returns a nonzero exit code.

## Current scope

Tested with **MySQL 8.0.34**; view dependency discovery requires MySQL 8.0.13 or newer. Other server versions and MariaDB are not yet certified. This is a new API, not a drop-in replacement for MySqlBackup.NET.

Prevent schema changes during export. The default snapshot requires InnoDB; quiesce other engines before choosing `BackupConsistency.None`. Memory scales with the largest row/statement, not the whole database. Restore is not atomic, and definers and external schema references must be valid on the target. See [design and limitations](doc/DESIGN.md).

## License

[TheUnlicense](https://github.com/MySqlBackupNET/MySqlBackup.NET.RawBytes/blob/main/LICENSE) - public domain.

You're welcome.
