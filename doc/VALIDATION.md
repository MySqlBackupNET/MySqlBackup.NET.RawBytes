# Local validation — 2026-09-15

## Executed environment

- Windows; .NET SDK 10.0.400.
- MySQL Community Server 8.0.34, started as an isolated instance on `127.0.0.1:13318` with its own temporary data directory. The existing server on port 3306 was not used.
- MySQL `mysql` and `mysqldump` 8.0.34 command-line clients for independent interoperability checks.
- Library builds: netstandard2.0, net48, net8.0.
- Modern console target: net8.0, executed on the installed .NET 10.0.11 runtime through `RollForward=Major`.
- Framework console target: net48, executed on installed .NET Framework 4.8 (registry version 4.8.09037).

## Results

| Check | Result |
|---|---|
| Complete modern console suite, including live MySQL | **62 passed, 0 failed** |
| Complete .NET Framework console suite, including live MySQL | **60 passed, 0 failed** |
| Release build of all library and console targets | **0 warnings, 0 errors** |
| NuGet package creation | Successful; package not published |
| Temporary integration databases remaining | **0** |
| Temporary integration users remaining | **0** |

The two additional modern-runtime cases use `GC.GetAllocatedBytesForCurrentThread`, which is not available on .NET Framework. The warmed export measured **124,000 allocated bytes for both 1 row and 32,768 rows** in the tested fixture. The isolated value-encoding loop also passed its steady-state allocation threshold. These measurements establish an allocation regression baseline, not a speed comparison with another backup library.

Covered live paths include a BLOB with 18,000,000 bytes, exact protocol-fragment boundaries, gzip/non-seekable output, UTC timestamps, fractional precision 0–6, zero temporal values, generated and invisible columns, SRID 4326 geometry, nested views, stored routines and their creation-time collation, triggers, disabled events, foreign keys, JSON, binary values, non-UTF8 source text columns, concurrent writes under an InnoDB snapshot, and session/error recovery.

Authentication tests exercised native password, caching-SHA2 full and cached authentication, a real TLS handshake with a certificate pin, and rejection of an incorrect pin. Both directions of interoperability used independent MySQL command-line tools.

## Limits of this evidence

The GitHub Actions workflow is supplied but was not dispatched from this local session. Linux, a native .NET 8 runtime, MySQL 8.4/newer releases, older MySQL, and MariaDB were not exercised here. The netstandard2.0 assembly was compiled and packaged but was not separately loaded by the console suite. The TLS test used certificate pinning; it did not install a trusted root certificate or exercise a public CA chain. No multi-gigabyte throughput or long-duration stress benchmark was performed.

See [tests/README.md](../tests/README.md) for reproducible commands, prerequisites, and how failures affect the exit code.
