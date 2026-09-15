using System;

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
        public bool SplitRows { get; set; }
        /// <summary>Strict output byte limit per INSERT, including punctuation and newline. A single oversized row fails explicitly.</summary>
        public int MaxInsertBytes { get; set; } = 1024 * 1024;
        public BackupConsistency Consistency { get; set; } = BackupConsistency.InnoDbSnapshot;
        /// <summary>Called once a complete table has been consumed. Do not reuse the connection in this callback.</summary>
        public Action<string, long> TableCompleted { get; set; }
    }
    public sealed class RestoreOptions
    {
        public int MaxStatementBytes { get; set; } = 128 * 1024 * 1024;
        /// <summary>Reject statements producing server warnings (data truncation, coercion, etc.).</summary>
        public bool FailOnWarnings { get; set; } = true;
        public Action<long> StatementCompleted { get; set; }
    }
}
