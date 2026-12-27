using System;
using System.IO;
using System.Threading;

namespace MySqlBackup.RawBytes
{
    public sealed class RestoreEngine
    {
        readonly MySqlConnection connection;
        public RestoreEngine(MySqlConnection connection) { this.connection = connection ?? throw new ArgumentNullException(nameof(connection)); }

        /// <summary>Executes a UTF-8 SQL stream. Fails on the first error. Caller owns both streams and connection.</summary>
        public long Restore(Stream input, RestoreOptions options = null, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (input == null || !input.CanRead) throw new ArgumentException("Input must be readable.", nameof(input));
            options = options ?? new RestoreOptions();
            cancellationToken.ThrowIfCancellationRequested();
            if ((connection.ServerStatus & 1) != 0) throw new InvalidOperationException("Restore requires a connection outside a transaction.");
            var saved = new SessionState(connection);
            var mode = new SqlMode(); mode.Set(saved.Mode);
            long statements = 0;
            bool pending = false;
            Exception failure = null;
            try
            {
                var reader = new SqlScriptReader(input, Math.Min(options.MaxStatementBytes, connection.MaxPacketBytes - 1), mode, cancellationToken);
                Action finish = () =>
                {
                    if (!pending) return;
                    pending = false; connection.EndCommand(cancellationToken);
                    if (options.FailOnWarnings) CheckWarnings(statements + 1, cancellationToken);
                    // INSERT/REPLACE cannot change the caller's SQL mode; the next statement was scanned on that basis.
                    if (mode.NoBackslashEscapes != ((connection.ServerStatus & 512) != 0)) throw new InvalidDataException("SQL mode changed during a data statement.");
                    statements++; options.StatementCompleted?.Invoke(statements);
                };
                reader.Read((bytes, length) =>
                {
                    finish();
                    if (Starts(bytes, length, "INSERT ") || Starts(bytes, length, "REPLACE "))
                    {
                        // Scan the next statement while the server executes this one.
                        connection.BeginCommand(bytes, length, cancellationToken); pending = true; return;
                    }
                    connection.Command(bytes, length, null, null, cancellationToken);
                    if (options.FailOnWarnings) CheckWarnings(statements + 1, cancellationToken);
                    // Query authoritative SQL mode after control/DDL statements.
                    mode.Set(connection.Query("SELECT @@SESSION.sql_mode", cancellationToken).Text(0, 0));
                    statements++; options.StatementCompleted?.Invoke(statements);
                });
                finish();
                return statements;
            }
            catch (Exception ex)
            {
                failure = ex;
                // A scanner failure can leave one response unread. Its own error is secondary.
                if (pending && connection.IsOpen) { pending = false; try { connection.EndCommand(default(CancellationToken)); } catch (Exception late) { ex.Data["PendingStatementError"] = late; } }
                throw;
            }
            finally
            {
                try { saved.Restore(connection); }
                catch (Exception cleanup) { connection.Dispose(); if (failure == null) throw; failure.Data["SessionRestoreError"] = cleanup; }
            }
        }
        // Purely syntactic deprecations: ordinary SHOW CREATE output triggers these (TINYINT(1), ZEROFILL,
        // FLOAT(M,D), utf8mb3), and they never describe a change to data or schema.
        // 1287/1681: deprecated syntax; 3719/3778: deprecated utf8 alias/collation.
        static bool IsDeprecation(string code) { return code == "1287" || code == "1681" || code == "3719" || code == "3778"; }
        void CheckWarnings(long statement, CancellationToken token)
        {
            int count = connection.WarningCount;
            if (count == 0) return;
            var warnings = connection.Query("SHOW WARNINGS", token);
            int code = warnings.IndexOf("Code"), message = warnings.IndexOf("Message"), harmless = 0;
            string detail = "";
            for (int i = 0; i < warnings.Rows.Count; i++)
            {
                if (IsDeprecation(warnings.Text(i, code))) { harmless++; continue; }
                if (detail.Length == 0) detail = " First: " + warnings.Text(i, code) + " " + warnings.Text(i, message);
            }
            // The server lists at most max_error_count warnings; unseen ones are not assumed harmless.
            if (harmless >= count) return;
            throw new InvalidDataException("Restore statement " + statement + " produced " + count + " server warning(s). Inspect SHOW WARNINGS before accepting this dump." + detail);
        }
        static bool Starts(byte[] b, int n, string prefix)
        {
            if (n < prefix.Length) return false;
            for (int i = 0; i < prefix.Length; i++)
            { int c = b[i]; if (c >= 'a' && c <= 'z') c -= 32; if (c != prefix[i]) return false; }
            return true;
        }
    }
}
