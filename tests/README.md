# Automated console tests

No test framework or MySQL driver package is required. Each test makes assertions; exceptions and mismatches fail the process with exit code 1. Usage errors return 2. All tests run even when an earlier test fails. The console prints each result and a final count.

## Offline suite

```sh
dotnet run --project tests/MySqlBackup.RawBytes.Tests -c Release -f net8.0
```

On Windows, exercise .NET Framework too:

```sh
dotnet run --project tests/MySqlBackup.RawBytes.Tests -c Release -f net48
```

Tests include exact 16 MB protocol boundaries and continuation terminators, 64 KB growth, truncated packets, sequence errors, cancellation, length-encoded limits, all 256 binary values, Unicode/escaping, negative and zero temporal values, exact output-size estimation, short input reads, custom delimiters, comments, SQL modes, malformed SQL, and allocation limits.

The modern test executable can roll forward to a newer installed .NET runtime. The library's explicit targets are still net8.0, net48, and netstandard2.0.

## Live integration suite

Use a disposable **MySQL 8.0** test server with `max_allowed_packet` at least 64 MB. The complete suite needs permission to create/drop its own databases and temporary users, create stored functions, and read definitions. Set `log_bin_trust_function_creators=ON` on the disposable server if required. The test user needs access to both native-password and caching-SHA2 plugins. Do not use production credentials.

Example PowerShell environment configuration:

```powershell
$env:MYSQL_TEST_HOST = '127.0.0.1'
$env:MYSQL_TEST_PORT = '13318'
$env:MYSQL_TEST_USER = 'root'
$env:MYSQL_TEST_PASSWORD = '' # disposable local server only
$env:MYSQL_TEST_TLS = 'false'
$env:MYSQL_TEST_ALLOW_KEY_RETRIEVAL = 'true'
$env:MYSQL_TEST_CLI = 'D:\mysql\mysql8\bin\mysql.exe'
$env:MYSQL_TEST_DUMP_CLI = 'D:\mysql\mysql8\bin\mysqldump.exe'
$env:MYSQL_TEST_CERT_SHA256 = '<SHA256 of the test server certificate DER>'
dotnet run --project tests/MySqlBackup.RawBytes.Tests -c Release -f net8.0 -- --integration
```

Get the public server-certificate pin with OpenSSL:

```sh
openssl x509 -in server-cert.pem -outform DER | openssl dgst -sha256
```

Set `MYSQL_TEST_CERT_SHA256` to the 64 hexadecimal digits, without the command's label. On Windows you can also decode the certificate's PEM base64 and hash the DER with `SHA256.Create()`. The private key is never needed. The dedicated TLS test uses the pin even if other local test connections disable TLS, and verifies rejection of an incorrect pin.

All database names start with `rawbytes_test_` followed by a generated GUID. Temporary user names are generated too. They are removed in `finally`/`Dispose`; existing application databases are not selected for mutation. After an abrupt process termination, temporary fixtures may remain for inspection/manual cleanup.

Integration mode includes the offline suite and requires the complete environment. Missing CLI paths, credentials, or the certificate pin are failures, not silent passes.

### What integration tests prove

- Length-framed SHA-256 comparisons of exact source/restored cell bytes distinguish NULL, empty values, cell boundaries, and row boundaries.
- Table DDL is compared independently, including defaults, comments, generated columns, and keys.
- Unicode, all binary byte values, JSON, ENUM/SET, latin1 text, floating point, large decimals, invisible columns, SRIDs, and temporal precision 0–6 round-trip.
- Non-seekable gzip export restores correctly and caller streams stay open.
- An 18,000,000-byte BLOB crosses both receive and restore-command packet boundaries.
- A concurrent writer changes a later table while the snapshot still exports the original value.
- Views resolve to the target schema, routines execute, triggers do not fire during initial data loading, and disabled events stay disabled.
- Stored routines retain their creation-time database collation even after the source database defaults change.
- SQL errors, warnings, output failures, oversized rows, and cancellation do not become successful results.
- Native-password, caching-SHA2 full/fast authentication, and TLS certificate pinning work against a real server.
- The mysql CLI imports our export; our restore engine imports a mysqldump export.
- Modern-runtime allocation measurements compare 1 row with 32,768 rows and enforce a fixed tolerance. This is an allocation regression check, not a comparative throughput benchmark.

## CI

`.github/workflows/test.yml` runs offline tests on Windows and Linux, including net48 on Windows, plus the full live suite against an isolated MySQL 8.0 container. CI provisioning is separate from the library: Docker and the MySQL command-line clients are test tools, never runtime dependencies.

## Scope of evidence

See [VALIDATION.md](../doc/VALIDATION.md) for the locally executed server/runtime combinations. Passing on one server does not certify every MySQL release. This suite does not currently measure multi-gigabyte throughput, test server failover, or certify MariaDB/older MySQL compatibility.
