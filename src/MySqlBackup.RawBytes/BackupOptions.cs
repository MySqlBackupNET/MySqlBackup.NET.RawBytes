using System;
using System.Collections.Generic;

namespace MySqlBackup.RawBytes
{
    public enum BackupConsistency
    {
        /// <summary>One repeatable-read snapshot. Rejects non-InnoDB tables; concurrent DDL must be prevented by the caller.</summary>
        InnoDbSnapshot,
        /// <summary>No snapshot or locks. For databases quiesced by the caller.</summary>
        None
    }
    public sealed class BackupOptions
    {
        public bool Schema { get; set; } = true;
        public bool Data { get; set; } = true;
        public bool DropExisting { get; set; } = true;
        public bool Views { get; set; } = true;
        public bool Routines { get; set; } = true;
        public bool Triggers { get; set; } = true;
        public bool Events { get; set; } = true;
        /// <summary>
        /// Exact names of the tables to export; null exports the whole schema. Unknown names and an empty list fail.
        /// Only triggers of these tables are included, and a view only when it is named here too.
        /// Routines and events do not belong to a table and still follow their own options.
        /// </summary>
        public ICollection<string> Tables { get; set; }
        public bool SplitRows { get; set; }
        /// <summary>Strict output byte limit per INSERT, including punctuation and newline. A single oversized row fails explicitly.</summary>
        public int MaxInsertBytes { get; set; } = 1024 * 1024;
        public BackupConsistency Consistency { get; set; } = BackupConsistency.InnoDbSnapshot;
        /// <summary>
        /// Number of extra connections reading tables at the same time; 1 exports over the main connection only.
        /// The dump then holds all table definitions first and INSERTs of different tables interleaved in no fixed order.
        /// With InnoDbSnapshot this briefly takes READ locks on the exported tables (LOCK TABLES privilege).
        /// </summary>
        public int ParallelConnections { get; set; } = 1;
        /// <summary>Opens one more connection to the same server; required for parallel export, which closes it afterwards.</summary>
        public Func<MySqlConnection> OpenConnection { get; set; }
        /// <summary>Called once a complete table has been consumed. Do not reuse the connection in this callback.</summary>
        public Action<string, long> TableCompleted { get; set; }
    }
    public sealed class RestoreOptions
    {
        public int MaxStatementBytes { get; set; } = 128 * 1024 * 1024;
        /// <summary>Reject statements producing server warnings (data truncation, coercion, etc.). Syntax deprecation notices are ignored.</summary>
        public bool FailOnWarnings { get; set; } = true;
        public Action<long> StatementCompleted { get; set; }
    }
}
