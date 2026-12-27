using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace MySqlBackup.RawBytes.Tests
{
    internal static class IntegrationTests
    {
        internal static void Register(Suite suite)
        {
            suite.Add("live / raw bytes, schema objects, session state, gzip round trip", RoundTrip);
            suite.Add("live / split INSERTs obey exact byte limits", Batches);
            suite.Add("live / schema-only and data-only exports", PartialExports);
            suite.Add("live / selected tables only", SelectedTables);
            suite.Add("live / multi-packet 17 MB BLOB round trip", LargeBlob);
            suite.Add("live / consistent snapshot while another connection writes", Snapshot);
            suite.Add("live / reject nontransactional tables by default", NonTransactional);
            suite.Add("live / failure, warning, cancellation and connection recovery", Failures);
            suite.Add("live / restore failures while an INSERT is in flight", InFlightFailures);
            suite.Add("live / FLOAT values restore exactly", ExactFloats);
            suite.Add("live / deprecation warnings do not stop restore", DeprecationWarnings);
            suite.Add("live / parallel export restores identically", ParallelRoundTrip);
            suite.Add("live / parallel export shares one snapshot under concurrent transfers", ParallelSnapshot);
            suite.Add("live / parallel export failures release locks and connections", ParallelFailures);
            suite.Add("live / delimiter and SQL mode changes / multiple result sets", RestoreSyntax);
            suite.Add("live / exact maximum command packet boundary", ExactCommand);
            suite.Add("live / native and caching_sha2 password authentication", PasswordAuth);
            suite.Add("live / TLS certificate pin and full password exchange", TlsAuth);
            suite.Add("live / temporal precision 0 through 6 and zero values", TemporalPrecision);
            suite.Add("live / foreign keys, JSON, ENUM, SET and text charsets", AdditionalTypes);
            suite.Add("live / stored routine creation-time database collation", RoutineContext);
            suite.Add("live / mysql CLI imports library export", CliImport);
            suite.Add("live / library imports mysqldump export", CliExport);
#if NET8_0_OR_GREATER
            suite.Add("live / allocation growth independent of row count", Allocations);
#endif
        }
        static ConnectionOptions Options(string db = null)
        {
            string host = Environment.GetEnvironmentVariable("MYSQL_TEST_HOST");
            string user = Environment.GetEnvironmentVariable("MYSQL_TEST_USER");
            if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(user))
                throw new InvalidOperationException("Integration mode requires MYSQL_TEST_HOST and MYSQL_TEST_USER. Set MYSQL_TEST_PORT, MYSQL_TEST_PASSWORD and MYSQL_TEST_TLS as needed.");
            return new ConnectionOptions {
                Host = host, User = user, Port = int.Parse(Environment.GetEnvironmentVariable("MYSQL_TEST_PORT") ?? "3306"),
                Password = Environment.GetEnvironmentVariable("MYSQL_TEST_PASSWORD") ?? "", Database = db,
                UseTls = Environment.GetEnvironmentVariable("MYSQL_TEST_TLS") != "false",
                AllowPublicKeyRetrieval = Environment.GetEnvironmentVariable("MYSQL_TEST_ALLOW_KEY_RETRIEVAL") == "true",
                ServerCertificateSha256 = Environment.GetEnvironmentVariable("MYSQL_TEST_CERT_SHA256"),
                MaxPacketBytes = 256 * 1024 * 1024, TimeoutSeconds = 30
            };
        }
        sealed class Fixture : IDisposable
        {
            internal readonly string Source = "rawbytes_test_" + Guid.NewGuid().ToString("N");
            internal readonly string Target = "rawbytes_test_" + Guid.NewGuid().ToString("N");
            internal readonly MySqlConnection Admin;
            internal MySqlConnection OpenSource() { return MySqlConnection.Open(Options(Source)); }
            internal MySqlConnection OpenTarget() { return MySqlConnection.Open(Options(Target)); }
            internal Fixture(bool seed = true)
            {
                Admin = MySqlConnection.Open(Options());
                try
                {
                    Admin.Execute("CREATE DATABASE " + Id(Source) + " CHARACTER SET utf8mb4");
                    Admin.Execute("CREATE DATABASE " + Id(Target) + " CHARACTER SET utf8mb4");
                    if (seed) using (var c = OpenSource()) Seed(c);
                }
                catch { Dispose(); throw; }
            }
            public void Dispose()
            {
                try
                {
                    // Names are generated here, never read from arguments or a config file.
                    Admin.Execute("DROP DATABASE IF EXISTS " + Id(Target));
                    Admin.Execute("DROP DATABASE IF EXISTS " + Id(Source));
                }
                finally { Admin.Dispose(); }
            }
        }
        static string Id(string text) { return SqlEncoding.Identifier(text); }
        static void Seed(MySqlConnection c)
        {
            c.Execute("SET NAMES utf8mb4");
            c.Execute("SET sql_mode='NO_AUTO_VALUE_ON_ZERO',time_zone='+00:00'");
            c.Execute("CREATE TABLE edge (id BIGINT UNSIGNED PRIMARY KEY AUTO_INCREMENT, txt LONGTEXT, bin LONGBLOB, n DECIMAL(65,30), f DOUBLE, d DATE, tm TIME(6), dt DATETIME(6), ts TIMESTAMP(6) NULL, bits BIT(16), g GEOMETRY) ENGINE=InnoDB COMMENT='hello world (quoted)' ");
            byte[] all = Enumerable.Range(0, 256).Select(x => (byte)x).ToArray();
            string text = "世界 🌍 O'Brien \\ \0\b\t\n\r\u001a\a\f\v %_ $$ -- # /* */";
            string hex = BitConverter.ToString(all).Replace("-", "");
            c.Execute("INSERT INTO edge VALUES (0," + SqlEncoding.Literal(text) + ",X'" + hex + "',12345678901234567890123456789012345.123456789012345678901234567890,1.2345678901234567,'0000-00-00','-00:00:00.000001','0000-00-00 00:00:00.000000','2026-01-02 03:04:05.123456',b'1010101011110000',ST_GeomFromText('POINT(1 2)',0))");
            c.Execute("INSERT INTO edge VALUES (1,REPEAT('a',70000),REPEAT(X'AB',70000),-1.000000000000000000000000000001,-1e-200,'1000-01-01','-838:59:59.123456','9999-12-31 23:59:59.999999',NULL,b'0000000000000000',NULL)");
            c.Execute("INSERT INTO edge VALUES (18446744073709551615,'',X'',NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL)");
            c.Execute("CREATE TABLE generated_values (id INT PRIMARY KEY, base INT, doubled INT AS (base*2) STORED, plusone INT AS (base+1) VIRTUAL) ENGINE=InnoDB");
            c.Execute("INSERT INTO generated_values (id,base) VALUES (1,10)");
            if (!c.ServerVersion.Contains("MariaDB") && !c.ServerVersion.StartsWith("5.", StringComparison.Ordinal))
            {
                c.Execute("ALTER TABLE generated_values ADD secret INT INVISIBLE DEFAULT 5");
                c.Execute("UPDATE generated_values SET secret=77");
                c.Execute("INSERT INTO edge (id,g) VALUES (2,ST_GeomFromText('POINT(100 20)',4326,'axis-order=long-lat'))");
            }
            c.Execute("CREATE TABLE " + Id("odd`表") + " (" + Id("semi;") + " VARCHAR(80) DEFAULT ')' COMMENT 'quote '' and )', id INT PRIMARY KEY) ENGINE=InnoDB COMMENT='hello world'");
            c.Execute("INSERT INTO " + Id("odd`表") + " VALUES ('value',1)");
            c.Execute("CREATE TABLE empty_table (id INT PRIMARY KEY) ENGINE=InnoDB");
            c.Execute("CREATE TABLE audit (id INT) ENGINE=InnoDB");
            c.Execute("CREATE FUNCTION increment_value(x INT) RETURNS INT DETERMINISTIC RETURN x+1");
            c.Execute("CREATE PROCEDURE read_values() BEGIN SELECT 'literal;$$'; SELECT COUNT(*) FROM edge; END");
            c.Execute("CREATE VIEW z_view AS SELECT id,txt,g FROM edge");
            c.Execute("CREATE VIEW a_view AS SELECT id,txt,ST_AsText(g) AS wkt FROM z_view");
            c.Execute("CREATE TRIGGER edge_insert AFTER INSERT ON edge FOR EACH ROW BEGIN INSERT INTO audit VALUES (1); END");
            c.Execute("CREATE EVENT disabled_event ON SCHEDULE EVERY 1 DAY DISABLE DO INSERT INTO audit VALUES (2)");
        }
        static MemoryStream Dump(MySqlConnection c, string db, BackupOptions o = null)
        { var result = new MemoryStream(); new BackupEngine(c).Export(db, result, o); result.Position = 0; return result; }
        static string Session(MySqlConnection c)
        { return string.Join("|", c.Query("SELECT @@sql_mode,@@time_zone,@@character_set_client,@@character_set_results,@@collation_connection,@@foreign_key_checks,@@unique_checks").Rows[0].Select(b => b == null ? "<NULL>" : Encoding.UTF8.GetString(b))); }
        static void Compare(Fixture f)
        {
            using (var a = f.OpenSource()) using (var b = f.OpenTarget())
            {
                a.Execute("SET NAMES utf8mb4"); b.Execute("SET NAMES utf8mb4");
                a.Execute("SET time_zone='+00:00'"); b.Execute("SET time_zone='+00:00'");
                foreach (string table in new[] { "edge", "generated_values", "odd`表", "empty_table", "audit" })
                {
                    var cols = a.Query("SHOW FULL COLUMNS FROM " + Id(table));
                    string projection = string.Join(",", cols.Rows.Select(r => Id(Encoding.UTF8.GetString(r[0]))));
                    Check.Bytes(Hash(a, "SELECT " + projection + " FROM " + Id(table) + (table == "audit" ? "" : " ORDER BY id")), Hash(b, "SELECT " + projection + " FROM " + Id(table) + (table == "audit" ? "" : " ORDER BY id")));
                    Check.Equal(a.Query("SHOW CREATE TABLE " + Id(table)).Text(0, 1), b.Query("SHOW CREATE TABLE " + Id(table)).Text(0, 1));
                }
                Check.Equal("11", b.Query("SELECT increment_value(10)").Text(0, 0));
                b.Execute("CALL read_values()"); // Must drain both resultsets and the final OK.
                Check.Equal("1", b.Query("SELECT 1").Text(0, 0));
                Check.Equal(a.Query("SELECT COUNT(*) FROM a_view").Text(0, 0), b.Query("SELECT COUNT(*) FROM a_view").Text(0, 0));
                string view = b.Query("SHOW CREATE VIEW a_view").Text(0, 1);
                Check.True(!view.Contains(f.Source), "View still references the source database.");
                Check.Equal("0", b.Query("SELECT COUNT(*) FROM audit").Text(0, 0));
                b.Execute("INSERT INTO edge (id,txt) VALUES (100,'trigger check')");
                Check.Equal("1", b.Query("SELECT COUNT(*) FROM audit").Text(0, 0));
                Check.Equal("DISABLED", b.Query("SELECT STATUS FROM information_schema.EVENTS WHERE EVENT_SCHEMA=" + SqlEncoding.Literal(f.Target)).Text(0, 0));
            }
        }
        static byte[] Hash(MySqlConnection c, string query)
        {
            using (var hash = SHA256.Create())
            {
                byte[] len = new byte[4];
                c.QueryRows(query, null, (bytes, starts, lengths) =>
                {
                    foreach (int n in new[] { lengths.Length })
                    { for (int k = 0; k < 4; k++) len[k] = (byte)(n >> (8 * k)); hash.TransformBlock(len, 0, 4, null, 0); }
                    for (int i = 0; i < lengths.Length; i++)
                    {
                        for (int k = 0; k < 4; k++) len[k] = (byte)(lengths[i] >> (8 * k));
                        hash.TransformBlock(len, 0, 4, null, 0);
                        if (lengths[i] > 0) hash.TransformBlock(bytes, starts[i], lengths[i], null, 0);
                    }
                }, default(CancellationToken));
                hash.TransformFinalBlock(new byte[0], 0, 0); return hash.Hash;
            }
        }
        static void RoundTrip()
        {
            using (var f = new Fixture()) using (var source = f.OpenSource()) using (var target = f.OpenTarget())
            {
                source.Execute("SET time_zone='+09:00',sql_mode='NO_BACKSLASH_ESCAPES'"); string before = Session(source);
                var output = new NonSeekingOutput();
                using (var gzip = new GZipStream(output, CompressionMode.Compress, true)) new BackupEngine(source).Export(f.Source, gzip);
                Check.True(!output.WasDisposed); Check.Equal(before, Session(source));
                target.Execute("SET time_zone='-07:00',sql_mode='ANSI_QUOTES,NO_BACKSLASH_ESCAPES'"); before = Session(target);
                output.Data.Position = 0;
                using (var gzip = new GZipStream(output.Data, CompressionMode.Decompress, true)) new RestoreEngine(target).Restore(gzip);
                Check.Equal(before, Session(target)); Compare(f);
            }
        }
        static void Batches()
        {
            using (var f = new Fixture()) using (var a = f.OpenSource()) using (var b = f.OpenTarget())
            {
                const int max = 220000;
                using (var dump = Dump(a, f.Source, new BackupOptions { SplitRows = true, MaxInsertBytes = max }))
                {
                    var parser = new SqlScriptReader(dump, 1024 * 1024, new SqlMode(), default(CancellationToken));
                    int inserts = 0;
                    parser.Read((bytes, n) => { if (Encoding.ASCII.GetString(bytes, 0, Math.Min(n, 6)) == "INSERT") { Check.True(n + 2 <= max); inserts++; } });
                    Check.True(inserts >= 3); dump.Position = 0;
                    new RestoreEngine(b).Restore(dump); Compare(f);
                }
            }
        }
        static void PartialExports()
        {
            using (var f = new Fixture(false)) using (var a = f.OpenSource()) using (var b = f.OpenTarget())
            {
                a.Execute("CREATE TABLE t(id INT PRIMARY KEY, txt TEXT) ENGINE=InnoDB"); a.Execute("INSERT INTO t VALUES (1,'one'),(2,'two')");
                using (var dump = Dump(a, f.Source, new BackupOptions { Data = false })) new RestoreEngine(b).Restore(dump);
                Check.Equal("0", b.Query("SELECT COUNT(*) FROM t").Text(0, 0));
                using (var dump = Dump(a, f.Source, new BackupOptions { Schema = false })) new RestoreEngine(b).Restore(dump);
                Check.Equal("2", b.Query("SELECT COUNT(*) FROM t").Text(0, 0));
            }
        }
        static void SelectedTables()
        {
            using (var f = new Fixture(false)) using (var a = f.OpenSource()) using (var b = f.OpenTarget())
            {
                a.Execute("CREATE TABLE log(id INT) ENGINE=InnoDB"); a.Execute("CREATE TABLE one(id INT PRIMARY KEY) ENGINE=InnoDB");
                a.Execute("CREATE TABLE " + Id("two, `x") + "(id INT PRIMARY KEY, one_id INT, FOREIGN KEY(one_id) REFERENCES one(id)) ENGINE=InnoDB");
                a.Execute("CREATE TABLE other(id INT) ENGINE=MyISAM"); // Not selected, so it must not block the snapshot.
                a.Execute("INSERT INTO one VALUES (1),(2)"); a.Execute("INSERT INTO " + Id("two, `x") + " VALUES (1,2)");
                a.Execute("CREATE TRIGGER one_trigger AFTER INSERT ON one FOR EACH ROW INSERT INTO log VALUES (1)");
                a.Execute("CREATE TRIGGER log_trigger BEFORE INSERT ON log FOR EACH ROW SET NEW.id=5");
                a.Execute("CREATE VIEW one_view AS SELECT * FROM one"); a.Execute("CREATE FUNCTION one_function() RETURNS INT DETERMINISTIC RETURN 1");
                string tables = "SELECT GROUP_CONCAT(TABLE_NAME ORDER BY TABLE_NAME SEPARATOR '|') FROM information_schema.TABLES WHERE TABLE_SCHEMA=" + SqlEncoding.Literal(f.Target);
                string triggers = "SELECT GROUP_CONCAT(TRIGGER_NAME) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA=" + SqlEncoding.Literal(f.Target);
                foreach (int parallel in new[] { 1, 2 })
                {
                    var options = new BackupOptions { Tables = new[] { "one", "two, `x" }, ParallelConnections = parallel, OpenConnection = f.OpenSource };
                    using (var dump = Dump(a, f.Source, options)) new RestoreEngine(b).Restore(dump);
                    Check.Equal("one|two, `x", b.Query(tables).Text(0, 0)); Check.Equal("one_trigger", b.Query(triggers).Text(0, 0));
                    Check.Equal("2", b.Query("SELECT COUNT(*) FROM one").Text(0, 0)); Check.Equal("2", b.Query("SELECT one_id FROM " + Id("two, `x")).Text(0, 0));
                    Check.Equal("1", b.Query("SELECT one_function()").Text(0, 0));
                }
                using (var dump = Dump(a, f.Source, new BackupOptions { Tables = new[] { "one", "one_view" } })) new RestoreEngine(b).Restore(dump);
                Check.Equal("2", b.Query("SELECT COUNT(*) FROM one_view").Text(0, 0));
                Check.True(Check.Throws<InvalidOperationException>(() => Dump(a, f.Source, new BackupOptions { Tables = new[] { "one", "absent" } })).Message.Contains("absent"));
                Check.Throws<ArgumentException>(() => Dump(a, f.Source, new BackupOptions { Tables = new string[0] }));
                Check.True(a.IsOpen);
            }
        }
        static void LargeBlob()
        {
            using (var f = new Fixture(false)) using (var a = f.OpenSource()) using (var b = f.OpenTarget())
            {
                a.Execute("CREATE TABLE t(id INT PRIMARY KEY, payload LONGBLOB) ENGINE=InnoDB");
                a.Execute("INSERT INTO t VALUES(1, REPEAT(X'00ABFF',6000000))");
                using (var dump = Dump(a, f.Source, new BackupOptions { MaxInsertBytes = 40 * 1024 * 1024 }))
                    new RestoreEngine(b).Restore(dump);
                Check.Bytes(Hash(a, "SELECT * FROM t"), Hash(b, "SELECT * FROM t"));
            }
        }
        static void Snapshot()
        {
            using (var f = new Fixture(false)) using (var a = f.OpenSource()) using (var writer = f.OpenSource()) using (var b = f.OpenTarget())
            {
                a.Execute("CREATE TABLE a(id INT) ENGINE=InnoDB"); a.Execute("CREATE TABLE z(id INT) ENGINE=InnoDB");
                a.Execute("INSERT INTO a VALUES(1)"); a.Execute("INSERT INTO z VALUES(1)");
                using (var dump = Dump(a, f.Source, new BackupOptions { TableCompleted = (t, n) => { if (t == "a") writer.Execute("UPDATE z SET id=2"); } }))
                    new RestoreEngine(b).Restore(dump);
                Check.Equal("1", b.Query("SELECT id FROM z").Text(0, 0)); Check.Equal("2", a.Query("SELECT id FROM z").Text(0, 0));
            }
        }
        static void NonTransactional()
        {
            using (var f = new Fixture(false)) using (var a = f.OpenSource())
            {
                a.Execute("CREATE TABLE t(id INT) ENGINE=MyISAM");
                Check.Throws<NotSupportedException>(() => new BackupEngine(a).Export(f.Source, Stream.Null));
                Check.True(a.IsOpen); new BackupEngine(a).Export(f.Source, Stream.Null, new BackupOptions { Consistency = BackupConsistency.None });
            }
        }
        static void Failures()
        {
            using (var f = new Fixture())
            {
                using (var a = f.OpenSource())
                {
                    var output = new NonSeekingOutput { FailAfter = 100000 };
                    Check.Throws<IOException>(() => new BackupEngine(a).Export(f.Source, output));
                    Check.True(!a.IsOpen, "Output failure while rows are unread must invalidate connection."); Check.True(!output.WasDisposed);
                }
                using (var a = f.OpenSource())
                {
                    Check.Throws<InvalidDataException>(() => new BackupEngine(a).Export(f.Source, Stream.Null, new BackupOptions { MaxInsertBytes = 128 }));
                    Check.True(!a.IsOpen);
                }
                using (var a = f.OpenSource())
                {
                    string before = Session(a);
                    Check.Throws<OperationCanceledException>(() => new BackupEngine(a).Export(f.Source, Stream.Null, null, new CancellationToken(true)));
                    if (a.IsOpen) Check.Equal(before, Session(a));
                }
                using (var b = f.OpenTarget())
                {
                    string before = Session(b);
                    Check.Throws<MySqlServerException>(() => RestoreText(b, "SET time_zone='+03:00'; INVALID SQL HERE;CREATE TABLE should_not_exist(id INT);"));
                    Check.Equal(before, Session(b)); Check.Equal("0", b.Query("SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=" + SqlEncoding.Literal(f.Target)).Text(0, 0));
                    b.Execute("CREATE TABLE t(id INT)");
                    Check.Throws<InvalidDataException>(() => RestoreText(b, "SET sql_mode=''; INSERT INTO t VALUES('not a number');"));
                    Check.Equal(before, Session(b));
                }
            }
        }
        static void RestoreText(MySqlConnection c, string text)
        { using (var input = new MemoryStream(Encoding.UTF8.GetBytes(text))) new RestoreEngine(c).Restore(input); }
        static BackupOptions Parallel(Fixture f, int connections, int maxInsert = 1024 * 1024)
        { return new BackupOptions { ParallelConnections = connections, OpenConnection = f.OpenSource, MaxInsertBytes = maxInsert }; }
        static List<string> Statements(MemoryStream dump)
        {
            var result = new List<string>(); dump.Position = 0;
            new SqlScriptReader(dump, 64 * 1024 * 1024, new SqlMode(), default(CancellationToken)).Read((b, n) => result.Add(Convert.ToBase64String(b, 0, n)));
            dump.Position = 0; return result;
        }
        static void ParallelRoundTrip()
        {
            using (var f = new Fixture()) using (var a = f.OpenSource()) using (var b = f.OpenTarget())
            {
                // Many blocks per table, so that statements really interleave and buffers are recycled.
                foreach (string t in new[] { "big1", "big2" })
                {
                    a.Execute("CREATE TABLE " + t + "(id INT PRIMARY KEY, txt VARCHAR(400)) ENGINE=InnoDB");
                    a.Execute("SET SESSION cte_max_recursion_depth=100000");
                    a.Execute("INSERT INTO " + t + " WITH RECURSIVE s AS (SELECT 1 n UNION ALL SELECT n+1 FROM s WHERE n<20000) SELECT n,REPEAT(CONCAT('it''s ',n,'\\n'),20) FROM s");
                }
                string before = Session(a);
                foreach (int max in new[] { 220000, 1024 * 1024 })
                {
                    var serial = Statements(Dump(a, f.Source, new BackupOptions { MaxInsertBytes = max }));
                    foreach (int connections in new[] { 2, 4, 16 })
                    {
                        var completed = new Dictionary<string, long>(); int thread = Thread.CurrentThread.ManagedThreadId;
                        var options = Parallel(f, connections, max);
                        options.TableCompleted = (t, n) => { Check.Equal(thread, Thread.CurrentThread.ManagedThreadId); completed.Add(t, n); };
                        var statements = Statements(Dump(a, f.Source, options));
                        Check.Equal(serial.Count, statements.Count);
                        Check.True(serial.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(statements.OrderBy(x => x, StringComparer.Ordinal)), "Parallel export changed a statement.");
                        Check.Equal(20000L, completed["big1"]); Check.Equal(0L, completed["empty_table"]); Check.Equal(7, completed.Count);
                    }
                }
                Check.Equal(before, Session(a));
                using (var dump = Dump(a, f.Source, Parallel(f, 4))) new RestoreEngine(b).Restore(dump);
                foreach (string t in new[] { "big1", "big2" }) Check.Bytes(Hash(a, "SELECT * FROM " + t + " ORDER BY id"), Hash(b, "SELECT * FROM " + t + " ORDER BY id"));
                Compare(f);
            }
        }
        static void ParallelSnapshot()
        {
            using (var f = new Fixture(false)) using (var a = f.OpenSource()) using (var b = f.OpenTarget())
            {
                foreach (string t in new[] { "acct_a", "acct_b", "acct_c" })
                { a.Execute("CREATE TABLE " + t + "(id INT PRIMARY KEY, v INT NOT NULL) ENGINE=InnoDB"); a.Execute("INSERT INTO " + t + " VALUES(1,1000000)"); }
                bool stop = false; int commits = 0; Exception writerFailure = null;
                var writer = new Thread(() =>
                {
                    try
                    {
                        using (var w = f.OpenSource())
                            while (!Volatile.Read(ref stop))
                            {
                                w.Execute("START TRANSACTION"); w.Execute("UPDATE acct_a SET v=v-1");
                                w.Execute("UPDATE acct_c SET v=v+1"); w.Execute("COMMIT"); Interlocked.Increment(ref commits);
                            }
                    }
                    catch (Exception ex) { writerFailure = ex; }
                });
                writer.Start();
                try
                {
                    var seen = new HashSet<string>();
                    for (int i = 0; i < 40; i++)
                    {
                        using (var dump = Dump(a, f.Source, Parallel(f, 3))) new RestoreEngine(b).Restore(dump);
                        Check.Equal("2000000", b.Query("SELECT (SELECT v FROM acct_a)+(SELECT v FROM acct_c)").Text(0, 0));
                        seen.Add(b.Query("SELECT v FROM acct_a").Text(0, 0));
                    }
                    Check.True(seen.Count > 10, "The writer did not commit during the exports.");
                }
                finally { Volatile.Write(ref stop, true); writer.Join(); }
                if (writerFailure != null) throw writerFailure;
            }
        }
        static void ParallelFailures()
        {
            using (var f = new Fixture()) using (var a = f.OpenSource())
            {
                string before = Session(a);
                Func<string> threads = () => f.Admin.Query("SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE DB=" + SqlEncoding.Literal(f.Source)).Text(0, 0);
                Action recovered = () =>
                {
                    Check.True(a.IsOpen); Check.Equal(before, Session(a));
                    for (int i = 0; threads() != "1" && i < 100; i++) Thread.Sleep(50);
                    Check.Equal("1", threads());
                    using (var w = f.OpenSource()) w.Execute("UPDATE edge SET n=n"); // No lock left behind.
                    for (int i = 0; threads() != "1" && i < 100; i++) Thread.Sleep(50);
                };
                Check.Throws<ArgumentException>(() => new BackupEngine(a).Export(f.Source, Stream.Null, new BackupOptions { ParallelConnections = 2 }));
                Check.Throws<ArgumentOutOfRangeException>(() => new BackupEngine(a).Export(f.Source, Stream.Null, Parallel(f, 0)));
                recovered();
                Check.Throws<InvalidOperationException>(() => new BackupEngine(a).Export(f.Source, Stream.Null, new BackupOptions { ParallelConnections = 2, OpenConnection = () => a }));
                Check.True(a.IsOpen); recovered();
                // Output fails on the writer; a row fails on a worker.
                var output = new NonSeekingOutput { FailAfter = 100000 };
                Check.Throws<IOException>(() => new BackupEngine(a).Export(f.Source, output, Parallel(f, 3))); Check.True(!output.WasDisposed); recovered();
                Check.True(Check.Throws<InvalidDataException>(() => new BackupEngine(a).Export(f.Source, Stream.Null, Parallel(f, 3, 1000))).Message.Contains("MaxInsertBytes")); recovered();
                // Cancellation from a callback while other workers are active.
                using (var cancel = new CancellationTokenSource())
                {
                    var options = Parallel(f, 2); options.TableCompleted = (t, n) => cancel.Cancel();
                    Check.Throws<OperationCanceledException>(() => new BackupEngine(a).Export(f.Source, Stream.Null, options, cancel.Token));
                }
                recovered();
                // A long write transaction must not hang the export or keep blocking other writers.
                int wait = ParallelExporter.LockWaitSeconds; ParallelExporter.LockWaitSeconds = 1;
                try
                {
                    using (var w = f.OpenSource())
                    {
                        w.Execute("START TRANSACTION"); w.Execute("UPDATE edge SET n=1 WHERE id=1");
                        Check.Equal(1205, Check.Throws<MySqlServerException>(() => new BackupEngine(a).Export(f.Source, Stream.Null, Parallel(f, 2))).Number);
                        w.Execute("ROLLBACK");
                    }
                }
                finally { ParallelExporter.LockWaitSeconds = wait; }
                recovered(); new BackupEngine(a).Export(f.Source, Stream.Null, Parallel(f, 2)); recovered();
            }
        }
        static void ExactFloats()
        {
            using (var f = new Fixture(false)) using (var a = f.OpenSource()) using (var b = f.OpenTarget())
            {
                a.Execute("SET sql_mode=''");
                a.Execute("CREATE TABLE t(id INT PRIMARY KEY, v FLOAT, u FLOAT UNSIGNED, md FLOAT(7,4), " + Id("odd`f") + " FLOAT, d DOUBLE, twice FLOAT AS (v*2) STORED) ENGINE=InnoDB");
                var sql = new StringBuilder("INSERT INTO t(id,v,u,md," + Id("odd`f") + ",d) VALUES (1,1/3e0,16777216,999.9999,3.4028234663852886e38,0.1),(2,NULL,NULL,NULL,NULL,NULL),(3,1.401298464324817e-45,0,-0.0001,-0.1,1e300)");
                var random = new Random(754);
                for (int i = 4; i < 5000; i++)
                {
                    float value; do value = BitConverter.ToSingle(BitConverter.GetBytes(random.Next(int.MinValue, int.MaxValue)), 0); while (float.IsNaN(value) || float.IsInfinity(value) || Math.Abs(value) > 1e38f);
                    string text = ((double)value).ToString("G17", System.Globalization.CultureInfo.InvariantCulture);
                    sql.Append(",(" + i + "," + text + "," + text.TrimStart('-') + "," + (i / 7.0).ToString("G17", System.Globalization.CultureInfo.InvariantCulture) + "," + text + "," + text + ")");
                }
                a.Execute(sql.ToString());
                using (var dump = Dump(a, f.Source)) new RestoreEngine(b).Restore(dump);
                // Plain SELECT rounds FLOAT to six digits and would hide the loss; widen to DOUBLE to compare.
                string query = "SELECT id,v+0e0,u+0e0,md+0e0," + Id("odd`f") + "+0e0,d,twice+0e0 FROM t ORDER BY id";
                Check.Equal("4999", b.Query("SELECT COUNT(*) FROM t").Text(0, 0));
                Check.Bytes(Hash(a, query), Hash(b, query));
                Check.Equal(a.Query("CHECKSUM TABLE t").Text(0, 1), b.Query("CHECKSUM TABLE t").Text(0, 1));
            }
        }
        static void DeprecationWarnings()
        {
            using (var f = new Fixture(false)) using (var a = f.OpenSource()) using (var b = f.OpenTarget())
            {
                a.Execute("ALTER DATABASE CHARACTER SET utf8mb3 COLLATE utf8mb3_general_ci");
                a.Execute("CREATE TABLE t(id INT PRIMARY KEY, flag TINYINT(1), z INT(5) ZEROFILL, md FLOAT(7,4), ud DECIMAL(5,2) UNSIGNED, txt VARCHAR(20) COLLATE utf8mb3_unicode_ci) ENGINE=InnoDB DEFAULT CHARSET=utf8mb3");
                a.Execute("INSERT INTO t VALUES (1,1,42,1.5,2.25,'abc')");
                using (var dump = Dump(a, f.Source)) new RestoreEngine(b).Restore(dump);
                Check.Bytes(Hash(a, "SELECT * FROM t"), Hash(b, "SELECT * FROM t"));
                // Real data problems still fail, including alongside a tolerated deprecation.
                var error = Check.Throws<InvalidDataException>(() => RestoreText(b, "SET sql_mode=''; INSERT INTO t(id,flag) VALUES (2,999);"));
                Check.True(error.Message.Contains("1264"), error.Message);
                error = Check.Throws<InvalidDataException>(() => RestoreText(b, "SET sql_mode=''; CREATE TABLE mixed(flag TINYINT(1)) SELECT 999 AS flag;"));
                Check.True(error.Message.Contains("1264"), error.Message);
                // Warnings beyond max_error_count cannot be inspected, so they are not assumed harmless.
                Check.Throws<InvalidDataException>(() => RestoreText(b, "SET sql_mode='',max_error_count=1; CREATE TABLE hidden(a TINYINT(1), b TINYINT(1)) SELECT 1 AS a, 999 AS b;"));
                Check.True(b.IsOpen);
            }
        }
        static void InFlightFailures()
        {
            using (var f = new Fixture(false)) using (var c = f.OpenTarget())
            {
                c.Execute("CREATE TABLE t(id INT PRIMARY KEY) ENGINE=InnoDB");
                // The scanner fails after the INSERT was sent: its response must still be drained.
                Check.Throws<InvalidDataException>(() => RestoreText(c, "INSERT INTO t VALUES (1); SELECT 'unterminated"));
                Check.True(c.IsOpen); Check.Equal("1", c.Query("SELECT COUNT(*) FROM t").Text(0, 0));
                // Both the server and the scanner fail: the server error is kept as detail.
                var both = Check.Throws<InvalidDataException>(() => RestoreText(c, "INSERT INTO t VALUES (1); SELECT 'unterminated"));
                Check.True(both.Data["PendingStatementError"] is MySqlServerException); Check.True(c.IsOpen);
                // A failed INSERT stops the restore before the already-scanned next statement is sent.
                Check.Equal(1062, Check.Throws<MySqlServerException>(() => RestoreText(c, "INSERT INTO t VALUES (1); INSERT INTO t VALUES (2);")).Number);
                Check.Equal("1", c.Query("SELECT COUNT(*) FROM t").Text(0, 0));
                // A failing final INSERT has no successor and must still be reported.
                Check.Throws<MySqlServerException>(() => RestoreText(c, "INSERT INTO t VALUES (3); INSERT INTO t VALUES (3)"));
                Check.True(c.IsOpen); Check.Equal("2", c.Query("SELECT COUNT(*) FROM t").Text(0, 0));
            }
        }
        static void RestoreSyntax()
        {
            using (var f = new Fixture(false)) using (var c = f.OpenTarget())
            {
                RestoreText(c, "SET sql_mode='NO_BACKSLASH_ESCAPES';\nDELIMITER //\nCREATE PROCEDURE p() BEGIN SELECT 'trailing\\'; SELECT ''; SELECT 2; END//\nDELIMITER ;\nCALL p();\nSELECT ''; SELECT 1;");
                Check.Equal("1", c.Query("SELECT 1").Text(0, 0));
                RestoreText(c, "SET sql_mode='ANSI_QUOTES'; CREATE TABLE \"a\\\"(\"b\\\" INT); INSERT INTO \"a\\\" VALUES (1);");
                Check.Equal("1", c.Query("SELECT * FROM `a\\`").Text(0, 0));
            }
        }
        static void ExactCommand()
        {
            using (var c = MySqlConnection.Open(Options()))
            {
                string sql = "SELECT 1 /*" + new string(' ', PacketIO.FragmentSize - 1 - "SELECT 1 /**/".Length) + "*/";
                Check.Equal(PacketIO.FragmentSize - 1, Encoding.UTF8.GetByteCount(sql));
                Check.Equal("1", c.Query(sql).Text(0, 0)); Check.Equal("2", c.Query("SELECT 2").Text(0, 0));
            }
        }
        static void PasswordAuth()
        {
            using (var c = MySqlConnection.Open(Options()))
            {
                foreach (string plugin in new[] { "caching_sha2_password", "mysql_native_password" })
                {
                    string name = "rawbytes_" + Guid.NewGuid().ToString("N").Substring(0, 16);
                    string account = "'" + name + "'@'%'";
                    c.Execute("CREATE USER " + account + " IDENTIFIED WITH " + plugin + " BY 'temporary-test-password'");
                    try
                    {
                        var o = Options(); o.User = name; o.Password = "temporary-test-password"; o.AllowPublicKeyRetrieval = true;
                        using (var first = MySqlConnection.Open(o)) Check.Equal("1", first.Query("SELECT 1").Text(0, 0));
                        using (var cached = MySqlConnection.Open(o)) Check.Equal("2", cached.Query("SELECT 2").Text(0, 0));
                        o.Password = "incorrect"; Check.Throws<MySqlServerException>(() => { using (MySqlConnection.Open(o)) { } });
                    }
                    finally { c.Execute("DROP USER " + account); }
                }
            }
        }
        static void TlsAuth()
        {
            string pin = Environment.GetEnvironmentVariable("MYSQL_TEST_CERT_SHA256");
            if (string.IsNullOrEmpty(pin)) throw new InvalidOperationException("TLS integration requires MYSQL_TEST_CERT_SHA256 (SHA256 of the test server certificate DER).");
            using (var admin = MySqlConnection.Open(Options()))
            {
                string name = "rawbytes_tls_" + Guid.NewGuid().ToString("N").Substring(0, 12);
                string account = "'" + name + "'@'%'";
                admin.Execute("CREATE USER " + account + " IDENTIFIED WITH caching_sha2_password BY 'temporary-tls-password' REQUIRE SSL");
                try
                {
                    var o = Options(); o.User = name; o.Password = "temporary-tls-password"; o.UseTls = true; o.ServerCertificateSha256 = pin;
                    using (var c = MySqlConnection.Open(o)) Check.Equal("1", c.Query("SELECT 1").Text(0, 0));
                    o.ServerCertificateSha256 = new string('0', 64);
                    Check.Throws<System.Security.Authentication.AuthenticationException>(() => { using (MySqlConnection.Open(o)) { } });
                }
                finally { admin.Execute("DROP USER " + account); }
            }
        }
        static void TemporalPrecision()
        {
            using (var f = new Fixture(false)) using (var a = f.OpenSource()) using (var b = f.OpenTarget())
            {
                var columns = new List<string> { "id INT PRIMARY KEY" };
                var good = new List<string> { "1" }; var zero = new List<string> { "2" };
                for (int precision = 0; precision <= 6; precision++)
                {
                    columns.Add("t" + precision + " TIME(" + precision + ")");
                    columns.Add("d" + precision + " DATETIME(" + precision + ")");
                    columns.Add("s" + precision + " TIMESTAMP(" + precision + ")");
                    good.Add("'-12:34:56.123456'"); good.Add("'2025-01-02 03:04:05.123456'"); good.Add("'2025-01-02 03:04:05.123456'");
                    zero.Add("'00:00:00.000000'"); zero.Add("'0000-00-00 00:00:00.000000'"); zero.Add("'0000-00-00 00:00:00.000000'");
                }
                a.Execute("SET sql_mode='',time_zone='+09:00'");
                a.Execute("CREATE TABLE temporal (" + string.Join(",", columns) + ") ENGINE=InnoDB");
                a.Execute("INSERT INTO temporal VALUES (" + string.Join(",", good) + "),(" + string.Join(",", zero) + ")");
                using (var dump = Dump(a, f.Source))
                { b.Execute("SET time_zone='-08:00'"); new RestoreEngine(b).Restore(dump); }
                a.Execute("SET time_zone='+00:00'"); b.Execute("SET time_zone='+00:00'");
                Check.Bytes(Hash(a, "SELECT * FROM temporal ORDER BY id"), Hash(b, "SELECT * FROM temporal ORDER BY id"));
            }
        }
        static void AdditionalTypes()
        {
            using (var f = new Fixture(false)) using (var a = f.OpenSource()) using (var b = f.OpenTarget())
            {
                a.Execute("CREATE TABLE z_parent(id INT PRIMARY KEY) ENGINE=InnoDB");
                a.Execute("CREATE TABLE a_child(id INT PRIMARY KEY, parent INT, j JSON, e ENUM('a','b'), s SET('a','b'), txt VARCHAR(80) CHARACTER SET latin1, raw VARBINARY(10), FOREIGN KEY(parent) REFERENCES z_parent(id)) ENGINE=InnoDB");
                a.Execute("INSERT INTO z_parent VALUES(1)");
                a.Execute("INSERT INTO a_child VALUES(1,1,JSON_OBJECT('text','世界 🌍'),'b','a,b',_latin1 X'E9E0FF',X'00275CFF')");
                using (var dump = Dump(a, f.Source)) new RestoreEngine(b).Restore(dump);
                Check.Bytes(Hash(a, "SELECT * FROM a_child"), Hash(b, "SELECT * FROM a_child"));
                // A second restore must also handle existing dependent views/tables and constraints.
                using (var dump = Dump(a, f.Source)) new RestoreEngine(b).Restore(dump);
                Check.Bytes(Hash(a, "SELECT * FROM a_child"), Hash(b, "SELECT * FROM a_child"));
            }
        }
        static void RoutineContext()
        {
            using (var f = new Fixture(false)) using (var a = f.OpenSource()) using (var b = f.OpenTarget())
            {
                a.Execute("ALTER DATABASE CHARACTER SET latin1 COLLATE latin1_bin");
                a.Execute("SET sql_mode='ANSI_QUOTES,NO_BACKSLASH_ESCAPES'");
                a.Execute("CREATE FUNCTION text_charset(x VARCHAR(20)) RETURNS VARCHAR(20) DETERMINISTIC RETURN CHARSET(x)");
                a.Execute("ALTER DATABASE CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci");
                using (var dump = Dump(a, f.Source)) new RestoreEngine(b).Restore(dump);
                Check.Equal(a.Query("SELECT text_charset('abc')").Text(0, 0), b.Query("SELECT text_charset('abc')").Text(0, 0));
                Check.Equal("latin1_bin", b.Query("SELECT DATABASE_COLLATION FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA=" + SqlEncoding.Literal(f.Target)).Text(0, 0));
                Check.Equal("utf8mb4_general_ci", b.Query("SELECT DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=" + SqlEncoding.Literal(f.Target)).Text(0, 0));
            }
        }
        static ProcessStartInfo Cli(string executable, string arguments)
        {
            var o = Options();
            var info = new ProcessStartInfo(executable, "--no-defaults " + Argument("--host=" + o.Host) + " --port=" + o.Port + " " + Argument("--user=" + o.User) + " --default-character-set=utf8mb4 " + arguments) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            info.EnvironmentVariables["MYSQL_PWD"] = o.Password; return info;
        }
        static string Argument(string value)
        {
            var result = new StringBuilder("\""); int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                result.Append('\\', c == '"' ? slashes * 2 + 1 : slashes); result.Append(c); slashes = 0;
            }
            result.Append('\\', slashes * 2); return result.Append('"').ToString();
        }
        static string CliPath(string env)
        { string path = Environment.GetEnvironmentVariable(env); if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("Integration interoperability test requires " + env + "."); return path; }
        static void CliImport()
        {
            using (var f = new Fixture()) using (var a = f.OpenSource()) using (var dump = Dump(a, f.Source))
            using (var process = Process.Start(Cli(CliPath("MYSQL_TEST_CLI"), "--binary-mode " + f.Target)))
            {
                var error = process.StandardError.ReadToEndAsync(); var output = process.StandardOutput.ReadToEndAsync();
                dump.CopyTo(process.StandardInput.BaseStream); process.StandardInput.Close();
                if (!process.WaitForExit(60000)) { process.Kill(); throw new TimeoutException("mysql CLI timed out."); }
                Check.True(process.ExitCode == 0, error.GetAwaiter().GetResult()); output.GetAwaiter().GetResult(); Compare(f);
            }
        }
        static void CliExport()
        {
            using (var f = new Fixture()) using (var b = f.OpenTarget())
            using (var process = Process.Start(Cli(CliPath("MYSQL_TEST_DUMP_CLI"), "--single-transaction --skip-lock-tables --hex-blob --routines --events --triggers --set-gtid-purged=OFF " + f.Source)))
            {
                process.StandardInput.Close(); var error = process.StandardError.ReadToEndAsync();
                using (var dump = new MemoryStream())
                {
                    process.StandardOutput.BaseStream.CopyTo(dump);
                    if (!process.WaitForExit(60000)) { process.Kill(); throw new TimeoutException("mysqldump CLI timed out."); }
                    Check.True(process.ExitCode == 0, error.GetAwaiter().GetResult()); dump.Position = 0;
                    new RestoreEngine(b).Restore(dump); Compare(f);
                }
            }
        }
#if NET8_0_OR_GREATER
        static void Allocations()
        {
            using (var f = new Fixture(false)) using (var a = f.OpenSource())
            {
                a.Execute("CREATE TABLE t(id INT, txt VARCHAR(100), bin VARBINARY(100)) ENGINE=InnoDB");
                a.Execute("INSERT INTO t VALUES(1,'hello world',X'ABCD')");
                new BackupEngine(a).Export(f.Source, Stream.Null);
                long before = GC.GetAllocatedBytesForCurrentThread(); new BackupEngine(a).Export(f.Source, Stream.Null); long small = GC.GetAllocatedBytesForCurrentThread() - before;
                for (int i = 0; i < 15; i++) a.Execute("INSERT INTO t SELECT * FROM t");
                before = GC.GetAllocatedBytesForCurrentThread(); new BackupEngine(a).Export(f.Source, Stream.Null); long large = GC.GetAllocatedBytesForCurrentThread() - before;
                Console.WriteLine("  allocated: 1 row=" + small + ", 32768 rows=" + large);
                Check.True(large - small < 100000, "Allocation grew with row count: " + (large - small));
            }
        }
#endif
    }
}
