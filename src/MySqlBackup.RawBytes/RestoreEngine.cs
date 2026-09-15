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
            Exception failure = null;
            try
            {
                var reader = new SqlScriptReader(input, Math.Min(options.MaxStatementBytes, connection.MaxPacketBytes - 1), mode, cancellationToken);
                reader.Read((bytes, length) =>
                {
                    connection.Command(bytes, length, null, null, cancellationToken);
                    if (options.FailOnWarnings && connection.WarningCount != 0)
                        throw new InvalidDataException("Restore statement " + (statements + 1) + " produced " + connection.WarningCount + " server warning(s). Inspect SHOW WARNINGS before accepting this dump.");
                    // Query authoritative SQL mode after control/DDL statements. INSERT/REPLACE
                    // do not normally change parser mode; their server status still reports NBE.
                    bool data = Starts(bytes, length, "INSERT ") || Starts(bytes, length, "REPLACE ");
                    if (!data) mode.Set(connection.Query("SELECT @@SESSION.sql_mode", cancellationToken).Text(0, 0));
                    else mode.NoBackslashEscapes = (connection.ServerStatus & 512) != 0;
                    statements++; options.StatementCompleted?.Invoke(statements);
                });
                return statements;
            }
            catch (Exception ex) { failure = ex; throw; }
            finally
            {
                try { saved.Restore(connection); }
                catch (Exception cleanup) { connection.Dispose(); if (failure == null) throw; failure.Data["SessionRestoreError"] = cleanup; }
            }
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
