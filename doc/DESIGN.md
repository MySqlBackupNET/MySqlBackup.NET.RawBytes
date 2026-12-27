# Design, scope, and inherited requirements

## What the five reference documents contributed

The five original `.txt` documents remain unchanged. Their data-integrity requirements apply to this rewrite; driver-specific conversion code does not.

| Reference | Applied requirement | Implementation / tests |
|---|---|---|
| Converting .NET DateTime Objects to MySQL-Compliant SQL | Preserve zero dates, negative/long TIME, and precision 0–6 | Temporal values stay in server text-protocol form. No DateTime/TimeSpan construction, culture formatting, or precision reconstruction. Tests cover zero values and each fractional precision. |
| Handling Timestamps in MySQLBackup.NET | Use UTC on both sides and restore the original session timezone | Export normalizes its actual connection; SQL headers normalize import; both engines restore session state in `finally`. Tests use different positive and negative source/target offsets. |
| Understanding Escape Characters in MySQL and MySqlBackup.NET | Byte-safe escaping, identifier quoting, known SQL mode, actual encoded byte limits | Quote/backslash/NUL/BS/TAB/LF/CR/Ctrl-Z escaping; all other bytes remain intact. Binary data uses `X'...'`. INSERT size includes escaped data, prefix, separators, and terminator. |
| Understanding Delimiters and Routine Creation in MySQLBackup.NET | DELIMITER belongs to the client; routine bodies must arrive as one command | A streaming byte scanner handles quotes, comments, and delimiter changes across input read boundaries. Export chooses a delimiter absent from each definition. |
| Understanding Headers and Footers in MySqlBackup.NET SQL Dump Files | Preserve and restore charset, collation, SQL mode, timezone, constraint settings, and SQL notes | Matching SQL header/footer blocks plus independent engine cleanup. Tests compare session state after success and failure. |

Corrections to some examples in the original documents:

- DATETIME does not undergo TIMESTAMP's automatic session-timezone conversion.
- A C# bell/form-feed/vertical-tab character is a real control byte. It must not be replaced with the letter `a`, `f`, or `v`.
- A backslash-escaped quote under NO_BACKSLASH_ESCAPES can cause a syntax error; it is not guaranteed to yield a literal quote.
- NO_AUTO_VALUE_ON_ZERO preserves explicit zero values in auto-increment columns.
- Re-enabling foreign-key checks does not retroactively validate previously inserted rows. A successful import alone is not a proof of integrity.
- MySQL determines temporal precision from the column type, not the spelling originally supplied in an INSERT.

## Data path and memory

`TCP / TLS -> PacketIO reusable byte[] -> validated row offsets/lengths -> SQL encoding -> BufferedSink -> caller Stream`

`PacketIO` validates packet sequence numbers, handles short reads, and reassembles logical messages across the 16,777,215-byte protocol boundary. A 256 KB read-ahead buffer serves many small packets per socket read; large payloads bypass it. Capacity grows only when a larger message arrives. No temporary row payload array is allocated and copied on every read. Length-encoded values are checked against the actual message length before output.

An export buffers one logical row, column metadata, schema definitions, the 256 KB read-ahead buffer, an 8 KB encoding scratch buffer, and a 128 KB output buffer. It does not buffer a table or INSERT batch. A row whose worst-case encoding fits both the output buffer and the remaining INSERT budget is encoded directly in one pass. Otherwise its exact encoded size is calculated first, so batch boundaries do not depend on which path is used. Rows larger than `MaxInsertBytes` fail explicitly; callers must choose a larger limit and a suitable server `max_allowed_packet`.

The largest row remains allocated on its connection for reuse. Restore scans the next statement while the server executes the current INSERT/REPLACE. It never sends a statement before the previous one has succeeded. If scanning fails meanwhile, the outstanding response is drained first, and any server error is attached as `Data["PendingStatementError"]`. Restore holds one statement plus its COM_QUERY payload, whose buffer is reused below about 4 MB; it may temporarily hold multiple statement-sized arrays while growing. Both paths have explicit limits. This is bounded streaming, not constant memory independent of row size or an allocation-free entire application. Metadata and commands legitimately use strings and objects.

FLOAT columns are selected as `column+0e0`. The server's text form of FLOAT has only six significant digits, while the widened DOUBLE is exact and restores the identical FLOAT. Other numeric types are selected unchanged.

Geometry uses the internal SRID plus WKB to emit `ST_GeomFromWKB`. MySQL 8 uses explicit longitude/latitude axis order to preserve the internal coordinates; SRID 0 and geographic SRID 4326 are tested. The value emitter also has a two-argument form for older servers, but full backup compatibility with those servers is not claimed.

`MySqlConnection.Query` intentionally buffers results and accepts one result set; use it for metadata and small queries. `Execute` drains multiple results. The exporter uses the internal streaming row callback, not `Query` for table data.

Encoding uses unsafe pointer code confined to `FastEncoding` and `BackupEngine.EncodeRow`, with SIMD on .NET 8+ and 8-byte word scanning elsewhere. Unit tests compare it with the scalar encoder on random rows and check the reserved bounds.

## Consistency and schema

Default data export starts a repeatable-read transaction with a consistent snapshot and rejects non-InnoDB base tables. It rolls back its read-only work afterward. `SET TRANSACTION` changes only the next transaction's isolation; the session's default isolation is not changed. An existing transaction or disabled autocommit is rejected.

The caller must prevent ALTER/DROP/RENAME/TRUNCATE and other schema changes throughout export. A transaction alone does not provide a schema snapshot. `BackupConsistency.None` is for an externally quiesced database; it does not acquire locks or promise consistency during writes.

### Parallel export (opt-in)

`BackupOptions.ParallelConnections` greater than 1, with `OpenConnection`, reads tables over that many extra connections. Workers fill blocks that contain only complete INSERT statements. The calling thread is the only writer of the output stream and the only caller of `TableCompleted`. All table definitions are written first; INSERTs of different tables then interleave in no fixed order, so two dumps of the same data need not be byte-identical. The block pool bounds memory at about three blocks per connection, each roughly 1 MB or the largest INSERT.

To share one snapshot, the main connection takes `LOCK TABLES ... READ` on the exported tables, every worker starts its consistent snapshot, and the locks are released before any rows are read. The lock waits for open transactions that wrote to those tables and blocks new writes meanwhile, so it gives up after 10 seconds. It needs the LOCK TABLES privilege. Every worker must reach the same server, which is checked by `server_uuid`. A single table is never split, so one dominant table limits the gain. Restore still uses one connection.
SHOW CREATE TABLE bytes are preserved without regex-based option stripping. Generated columns remain in DDL but are omitted from INSERT projections; invisible writable columns are included explicitly. Table defaults, comments, keys, and auto-increment state are retained.

Schema export writes the source database's default charset/collation using `ALTER DATABASE` on the selected target. It does not CREATE DATABASE or change the selected database. Functions/procedures precede views; views follow the server's `VIEW_TABLE_USAGE` dependency graph; triggers and events follow table data. Original definers, routine SQL mode, and connection collation are retained. For each stored object, its recorded creation-time database charset/collation is applied, then the current source defaults are restored. Definition text received as UTF-8 is sent as UTF-8.

Backtick-qualified references to the source schema in view/routine definitions are made relative to the selected target. This is not a general SQL migration engine: unquoted schema references, dynamic SQL strings, and external databases need application-specific treatment. Source and target should use compatible database settings. Table data does not pass through this metadata normalization.

Default object discovery needs sufficient privileges to see the entire intended schema and SHOW CREATE definitions. Restricted metadata visibility can hide objects. Missing privileges to read a discovered definition fail the export. Users, grants, replication coordinates, GTIDs, tablespaces, and server configuration are outside this logical database backup's scope.

Data-only import does not disable existing triggers or invent missing schema. Disabling trigger export while restoring into a schema with triggers also does not suppress those triggers. Prefer a fresh target for full verification. Existing object types must match the dump when using DROP statements.

## Restore and failure semantics

The scanner supports UTF-8 with or without BOM, single/double/backtick quoting, doubled quotes, SQL-mode-dependent backslashes, `-- ` and `#` line comments, block comments, executable MySQL/MariaDB comments, and line-oriented ASCII delimiters up to 64 bytes. It rejects unfinished quotes/comments and oversized statements. It is a SQL dump reader, not an implementation of every interactive mysql command (`SOURCE`, shell commands, etc.).

The server remains the authority on executable comment version gates and SQL syntax. After control/DDL statements, the engine queries the active SQL mode so subsequent quoting follows the real session state. Result sets, including empty first fields, are drained completely.

Restore stops on the first error. By default it also fails when a statement reports warnings, which may indicate coercion/truncation. Pure syntax deprecations (codes 1287, 1681, 3719, 3778), which ordinary DDL such as TINYINT(1) or utf8mb3 triggers, are ignored. If the server cannot list every warning, the restore fails. `FailOnWarnings=false` is an explicit relaxation. A failed statement is never reported as successfully completed. Already executed DDL and committed INSERTs are not rolled back; restores are not atomic.

The engines restore the listed session variables even when the dump has no footer. If transport, protocol, cancellation, or an output callback fails with unread data, the connection is closed rather than reused out of sync. Cleanup failures are attached to the original exception's `Data["SessionRestoreError"]`; the original failure is retained. A SQL ERR packet ends its command and ordinarily leaves the connection reusable.

Streams belong to the caller; the engines never dispose them or require seeking. Publish a backup file only after Export and stream finalization succeed. An exception may leave partial bytes in the output.

Connections and engines are synchronous and not safe for concurrent use. Cancellation is observed between reads and scanner steps; a blocked socket read is bounded by `TimeoutSeconds`. Arbitrary caller streams can block independently. No async API, pooling, automatic reconnect/retry, LOCAL INFILE, or protocol compression is provided.

## Authentication

TLS is enabled by default with the operating system's chain and hostname verification. An optional SHA-256 certificate pin replaces that validation with exact certificate identity. Disabling TLS requires explicit `UseTls=false`. Native password and caching_sha2_password fast/full authentication are supported. On an unencrypted connection, full caching-SHA2 authentication requires a pinned RSA public key or explicit opt-in to fetching the server's unauthenticated key. Credentials are never written into dumps.

## Primary references

- [MySQL packet framing](https://dev.mysql.com/doc/dev/mysql-server/latest/page_protocol_basic_packets.html)
- [MySQL TLS negotiation](https://dev.mysql.com/doc/dev/mysql-server/latest/page_protocol_basic_tls.html)
- [MySQL generated-column INSERT rules](https://dev.mysql.com/doc/refman/8.4/en/insert.html)
- [SHOW CREATE PROCEDURE and creation context](https://dev.mysql.com/doc/refman/8.0/en/show-create-procedure.html)
- [MySQL geometry formats](https://dev.mysql.com/doc/refman/8.0/en/gis-data-formats.html)
- [mysqldump consistency and limitations](https://dev.mysql.com/doc/refman/8.0/en/mysqldump.html)
