using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace MySqlBackup.RawBytes
{
    /// <summary>Exports raw text-protocol row slices without constructing per-cell values.</summary>
    public sealed class BackupEngine
    {
        readonly MySqlConnection connection;
        public BackupEngine(MySqlConnection connection) { this.connection = connection ?? throw new ArgumentNullException(nameof(connection)); }

        public void Export(string database, Stream output, BackupOptions options = null, CancellationToken cancellationToken = default(CancellationToken))
        {
            SqlEncoding.Identifier(database);
            if (output == null || !output.CanWrite) throw new ArgumentException("Output must be writable.", nameof(output));
            output = new BufferedSink(output);
            options = options ?? new BackupOptions();
            if (options.MaxInsertBytes < 64) throw new ArgumentOutOfRangeException(nameof(options.MaxInsertBytes));
            if (!Enum.IsDefined(typeof(BackupConsistency), options.Consistency)) throw new ArgumentOutOfRangeException(nameof(options.Consistency));
            cancellationToken.ThrowIfCancellationRequested();
            if ((connection.ServerStatus & 1) != 0 || (connection.ServerStatus & 2) == 0)
                throw new InvalidOperationException("Export requires an idle connection with autocommit enabled.");
            var saved = new SessionState(connection);
            bool transaction = false;
            Exception failure = null;
            try
            {
                SessionState.Normalize(connection);
                var schema = connection.Query("SELECT DEFAULT_CHARACTER_SET_NAME,DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=" + SqlEncoding.Literal(database), cancellationToken);
                if (schema.Rows.Count != 1) throw new InvalidOperationException("Database does not exist or is not visible: " + database);
                string databaseDefaults = "ALTER DATABASE CHARACTER SET " + SqlEncoding.Identifier(schema.Text(0, 0)) + " COLLATE " + SqlEncoding.Identifier(schema.Text(0, 1)) + ";\n";
                var tableInfo = connection.Query("SELECT TABLE_NAME,TABLE_TYPE,ENGINE FROM information_schema.TABLES WHERE TABLE_SCHEMA=" + SqlEncoding.Literal(database) + " ORDER BY TABLE_NAME", cancellationToken);
                var tables = new List<string>(); var views = new List<string>();
                foreach (var row in tableInfo.Rows)
                {
                    string name = Decode(row[0]), type = Decode(row[1]), engine = Decode(row[2]);
                    if (type == "VIEW") { if (options.Views && options.Schema) views.Add(name); continue; }
                    if (type != "BASE TABLE") throw new NotSupportedException("Unsupported schema object type: " + type);
                    if (options.Data && options.Consistency == BackupConsistency.InnoDbSnapshot && engine != "InnoDB")
                        throw new NotSupportedException("Consistent snapshot requires InnoDB; table " + name + " uses " + engine + ". Quiesce writes and select BackupConsistency.None if appropriate.");
                    tables.Add(name);
                }
                if (options.Data && options.Consistency == BackupConsistency.InnoDbSnapshot)
                {
                    connection.Execute("SET TRANSACTION ISOLATION LEVEL REPEATABLE READ", cancellationToken);
                    connection.Execute("START TRANSACTION WITH CONSISTENT SNAPSHOT", cancellationToken); transaction = true;
                }
                // Preflight all requested object definitions before emitting anything.
                var objects = options.Schema ? ReadObjects(database, options, views, cancellationToken) : new List<SchemaObject>();
                SqlEncoding.Text(output, "-- MySqlBackup.RawBytes\n" + SessionState.Header + "\n");
                if (options.Schema) SqlEncoding.Text(output, databaseDefaults);
                if (options.Schema && options.DropExisting)
                    foreach (string view in views) SqlEncoding.Text(output, "DROP VIEW IF EXISTS " + SqlEncoding.Identifier(view) + ";\n");
                // Triggers are recreated after rows; remove old ones before data-only INSERTs can fire.
                if (options.Schema && options.Triggers && options.DropExisting)
                    foreach (var obj in objects.Where(x => x.Kind == "TRIGGER")) Drop(output, obj);
                foreach (string table in tables)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string fqn = SqlEncoding.Identifier(database) + "." + SqlEncoding.Identifier(table);
                    if (options.Schema)
                    {
                        var ddl = connection.Query("SHOW CREATE TABLE " + fqn, cancellationToken);
                        if (options.DropExisting) SqlEncoding.Text(output, "DROP TABLE IF EXISTS " + SqlEncoding.Identifier(table) + ";\n");
                        // Keep the server's DDL exactly; no ad-hoc charset/parenthesis scanner.
                        byte[] b = ddl.Rows[0][ddl.IndexOf("Create Table")]; output.Write(b, 0, b.Length); SqlEncoding.Text(output, ";\n");
                    }
                    long rows = options.Data ? ExportRows(database, table, output, options, cancellationToken) : 0;
                    options.TableCompleted?.Invoke(table, rows);
                }
                if (transaction) { connection.Execute("ROLLBACK", cancellationToken); transaction = false; }

                // Functions precede views which may refer to them. Routines are never split on body semicolons.
                foreach (var obj in objects.Where(x => x.Kind == "FUNCTION" || x.Kind == "PROCEDURE")) WriteObject(output, obj, options, databaseDefaults);
                foreach (var obj in objects.Where(x => x.Kind == "VIEW"))
                {
                    WriteObject(output, obj, options, databaseDefaults);
                }
                foreach (var obj in objects.Where(x => x.Kind == "TRIGGER" || x.Kind == "EVENT")) WriteObject(output, obj, options, databaseDefaults);
                SqlEncoding.Text(output, "\n" + SessionState.Footer); output.Flush();
            }
            catch (Exception ex) { failure = ex; throw; }
            finally
            {
                try
                {
                    if (transaction && connection.IsOpen) connection.Execute("ROLLBACK");
                    saved.Restore(connection);
                }
                catch (Exception cleanup) { connection.Dispose(); if (failure == null) throw; failure.Data["SessionRestoreError"] = cleanup; }
            }
        }

        long ExportRows(string database, string table, Stream output, BackupOptions options, CancellationToken token)
        {
            string fqn = SqlEncoding.Identifier(database) + "." + SqlEncoding.Identifier(table);
            var metadata = connection.Query("SHOW FULL COLUMNS FROM " + fqn, token);
            int nameIndex = metadata.IndexOf("Field"), extraIndex = metadata.IndexOf("Extra");
            var names = new List<string>();
            foreach (var row in metadata.Rows)
            {
                string extra = Decode(row[extraIndex]) ?? "";
                // DEFAULT_GENERATED is writable; only computed columns must be omitted.
                if (extra.IndexOf("VIRTUAL GENERATED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    extra.IndexOf("STORED GENERATED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    extra.IndexOf("PERSISTENT GENERATED", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                names.Add(SqlEncoding.Identifier(Decode(row[nameIndex])));
            }
            string columnList = string.Join(",", names);
            byte[] prefix = SqlEncoding.Utf8.GetBytes("INSERT INTO " + SqlEncoding.Identifier(table) + " (" + columnList + ") VALUES ");
            byte[] scratch = new byte[8192];
            bool mysqlGeometry = !connection.ServerVersion.Contains("MariaDB") && !connection.ServerVersion.StartsWith("5.", StringComparison.Ordinal);
            ValueKind[] kinds = null;
            long rows = 0, batch = 0;
            int batchRows = 0;
            connection.QueryRows("SELECT " + (names.Count == 0 ? "1" : columnList) + " FROM " + fqn,
                cols => kinds = cols.Select(c => c.Kind).ToArray(),
                (bytes, starts, lengths) =>
                {
                    long rowSize = 2 + Math.Max(0, names.Count - 1);
                    for (int i = 0; i < names.Count; i++) rowSize += SqlEncoding.Size(bytes, starts[i], lengths[i], kinds[i], mysqlGeometry);
                    if (prefix.Length + rowSize + 2 > options.MaxInsertBytes)
                        throw new InvalidDataException("A row in " + table + " exceeds MaxInsertBytes after SQL encoding. Increase the limit and the restore server's max_allowed_packet.");
                    int separator = batchRows == 0 ? 0 : 2;
                    if (batchRows > 0 && batch + separator + rowSize + 2 > options.MaxInsertBytes)
                    { output.WriteByte((byte)';'); output.WriteByte((byte)'\n'); batchRows = 0; }
                    if (batchRows == 0) { output.Write(prefix, 0, prefix.Length); batch = prefix.Length; }
                    else { output.WriteByte((byte)','); output.WriteByte((byte)(options.SplitRows ? '\n' : ' ')); batch += 2; }
                    output.WriteByte((byte)'(');
                    for (int i = 0; i < names.Count; i++)
                    {
                        if (i != 0) output.WriteByte((byte)',');
                        SqlEncoding.Value(output, bytes, starts[i], lengths[i], kinds[i], scratch, mysqlGeometry);
                    }
                    output.WriteByte((byte)')'); batch += rowSize; batchRows++; rows++;
                }, token);
            if (connection.WarningCount != 0) throw new InvalidDataException("Reading table " + table + " produced server warnings; refusing a potentially lossy export.");
            if (batchRows > 0) { output.WriteByte((byte)';'); output.WriteByte((byte)'\n'); }
            return rows;
        }

        sealed class SchemaObject
        {
            internal string Kind, Name, Ddl, Mode, Collation, DatabaseCollation, DatabaseCharset;
        }
        List<SchemaObject> ReadObjects(string db, BackupOptions options, List<string> views, CancellationToken token)
        {
            var result = new List<SchemaObject>();
            // Use the server's dependency graph, not placeholder tables with guessed column types.
            if (views.Count != 0)
            {
                var usage = connection.Query("SELECT VIEW_NAME,TABLE_NAME FROM information_schema.VIEW_TABLE_USAGE WHERE VIEW_SCHEMA=" + SqlEncoding.Literal(db) + " AND TABLE_SCHEMA=" + SqlEncoding.Literal(db), token);
                var remaining = new List<string>(views);
                while (remaining.Count > 0)
                {
                    int index = remaining.FindIndex(v => !usage.Rows.Any(r => Decode(r[0]) == v && remaining.Contains(Decode(r[1]))));
                    if (index < 0) throw new InvalidDataException("Cyclic view dependencies.");
                    string name = remaining[index]; remaining.RemoveAt(index);
                    result.Add(ReadObject(db, "VIEW", name, token));
                }
            }
            if (options.Routines)
            {
                var routines = connection.Query("SELECT ROUTINE_TYPE,ROUTINE_NAME FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA=" + SqlEncoding.Literal(db) + " ORDER BY ROUTINE_TYPE,ROUTINE_NAME", token);
                foreach (var row in routines.Rows) result.Add(ReadObject(db, Decode(row[0]), Decode(row[1]), token));
            }
            if (options.Triggers)
            {
                var triggers = connection.Query("SELECT TRIGGER_NAME FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA=" + SqlEncoding.Literal(db) + " ORDER BY EVENT_OBJECT_TABLE,ACTION_TIMING,EVENT_MANIPULATION,ACTION_ORDER", token);
                foreach (var row in triggers.Rows) result.Add(ReadObject(db, "TRIGGER", Decode(row[0]), token));
            }
            if (options.Events)
            {
                var events = connection.Query("SELECT EVENT_NAME FROM information_schema.EVENTS WHERE EVENT_SCHEMA=" + SqlEncoding.Literal(db) + " ORDER BY EVENT_NAME", token);
                foreach (var row in events.Rows) result.Add(ReadObject(db, "EVENT", Decode(row[0]), token));
            }
            return result;
        }
        SchemaObject ReadObject(string db, string kind, string name, CancellationToken token)
        {
            var r = connection.Query("SHOW CREATE " + kind + " " + SqlEncoding.Identifier(db) + "." + SqlEncoding.Identifier(name), token);
            var result = new SchemaObject { Kind = kind, Name = name, Mode = "NO_AUTO_VALUE_ON_ZERO" };
            for (int i = 0; i < r.Columns.Length; i++)
            {
                string col = r.Columns[i].Name;
                if (col.StartsWith("Create ", StringComparison.OrdinalIgnoreCase) || col == "SQL Original Statement") result.Ddl = r.Text(0, i);
                if (col.Equals("sql_mode", StringComparison.OrdinalIgnoreCase)) result.Mode = r.Text(0, i);
                if (col.Equals("collation_connection", StringComparison.OrdinalIgnoreCase)) result.Collation = r.Text(0, i);
                if (col.Equals("Database Collation", StringComparison.OrdinalIgnoreCase)) result.DatabaseCollation = r.Text(0, i);
            }
            if (result.Ddl == null) throw new InvalidOperationException("Cannot read definition of " + kind + " " + name + ". Check SHOW CREATE privileges.");
            if (result.DatabaseCollation != null)
                result.DatabaseCharset = connection.Query("SELECT CHARACTER_SET_NAME FROM information_schema.COLLATIONS WHERE COLLATION_NAME=" + SqlEncoding.Literal(result.DatabaseCollation), token).Text(0, 0);
            result.Ddl = SqlEncoding.Unqualify(result.Ddl, db, result.Mode.Contains("NO_BACKSLASH_ESCAPES"));
            return result;
        }
        static void Drop(Stream output, SchemaObject obj)
        { SqlEncoding.Text(output, "DROP " + obj.Kind + " IF EXISTS " + SqlEncoding.Identifier(obj.Name) + ";\n"); }
        static void WriteObject(Stream output, SchemaObject obj, BackupOptions options, string databaseDefaults)
        {
            if (options.DropExisting && obj.Kind != "VIEW") Drop(output, obj);
            if (obj.DatabaseCollation != null)
                SqlEncoding.Text(output, "ALTER DATABASE CHARACTER SET " + SqlEncoding.Identifier(obj.DatabaseCharset) + " COLLATE " + SqlEncoding.Identifier(obj.DatabaseCollation) + ";\n");
            SqlEncoding.Text(output, "SET SQL_MODE=" + SqlEncoding.Literal(obj.Mode) + ";\n");
            if (obj.Collation != null) SqlEncoding.Text(output, "SET collation_connection=" + SqlEncoding.Literal(obj.Collation) + ";\n");
            string delimiter = "$$";
            while (obj.Ddl.Contains(delimiter)) delimiter += "$";
            if (delimiter.Length > 64) throw new InvalidDataException("Unable to select a safe routine delimiter.");
            SqlEncoding.Text(output, "DELIMITER " + delimiter + "\n" + obj.Ddl + delimiter + "\nDELIMITER ;\n");
            SqlEncoding.Text(output, "SET SQL_MODE='NO_AUTO_VALUE_ON_ZERO';\nSET NAMES utf8mb4;\n");
            if (obj.DatabaseCollation != null) SqlEncoding.Text(output, databaseDefaults);
        }
        static string Decode(byte[] bytes) { return bytes == null ? null : SqlEncoding.Utf8.GetString(bytes); }
    }
}
