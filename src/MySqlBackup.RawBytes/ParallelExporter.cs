using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace MySqlBackup.RawBytes
{
    // Reads tables over several connections. Each worker fills blocks holding only complete INSERT
    // statements; the calling thread is the single writer, so blocks may interleave in any order.
    // Memory is bounded by the block pool: a slow output makes the workers wait.
    internal sealed class ParallelExporter : IDisposable
    {
        internal delegate long TableReader(MySqlConnection connection, string table, BufferedSink output, CancellationToken token);
        // A lock request waiting behind a long transaction also blocks new writers, so give up early.
        internal static int LockWaitSeconds = 10;
        const int BlockTarget = 256 * 1024, RetainLimit = 8 * 1024 * 1024;

        sealed class Block : Stream
        {
            internal byte[] Data = new byte[1024 * 1024 + 64 * 1024];
            internal int Count;
            internal string CompletedTable;
            internal long Rows;
            public override void Write(byte[] source, int offset, int length)
            {
                if (length > Data.Length - Count)
                    Array.Resize(ref Data, (int)Math.Min(int.MaxValue - 64, Math.Max(Count + (long)length, Data.Length * 2L)));
                Buffer.BlockCopy(source, offset, Data, Count, length); Count += length;
            }
            internal void Reset()
            { Count = 0; CompletedTable = null; Rows = 0; if (Data.Length > RetainLimit) Data = new byte[1024 * 1024 + 64 * 1024]; }
            public override void Flush() { }
            public override bool CanRead => false;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => Count;
            public override long Position { get => Count; set => throw new NotSupportedException(); }
            public override int Read(byte[] b, int o, int c) { throw new NotSupportedException(); }
            public override long Seek(long o, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long v) { throw new NotSupportedException(); }
        }
        // Lets one BufferedSink per worker move from block to block.
        sealed class BlockTargetStream : Stream
        {
            internal Block Current;
            public override void Write(byte[] b, int o, int n) { Current.Write(b, o, n); }
            public override void Flush() { }
            public override bool CanRead => false;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] b, int o, int c) { throw new NotSupportedException(); }
            public override long Seek(long o, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long v) { throw new NotSupportedException(); }
        }

        readonly List<MySqlConnection> connections = new List<MySqlConnection>();

        /// <summary>Opens and checks the workers. The coordinator is the caller's connection.</summary>
        internal ParallelExporter(MySqlConnection coordinator, Func<MySqlConnection> open, int count, CancellationToken token)
        {
            try
            {
                string server = coordinator.Query("SELECT @@server_uuid", token).Text(0, 0);
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var c = open();
                    if (c == null || c == coordinator || connections.Contains(c)) throw new InvalidOperationException("OpenConnection must return a new connection on every call.");
                    connections.Add(c);
                    if ((c.ServerStatus & 1) != 0 || (c.ServerStatus & 2) == 0)
                        throw new InvalidOperationException("OpenConnection must return idle connections with autocommit enabled.");
                    // A load balancer or replica would silently break the shared snapshot.
                    if (c.Query("SELECT @@server_uuid", token).Text(0, 0) != server)
                        throw new InvalidOperationException("OpenConnection must connect to the same server as the main connection.");
                    SessionState.Normalize(c);
                }
            }
            catch { Dispose(); throw; }
        }

        /// <summary>
        /// Gives every worker the same snapshot. READ locks wait for transactions that wrote to these tables and
        /// hold off new writes, so no commit to them can fall between the first and last snapshot.
        /// </summary>
        internal void StartSnapshots(MySqlConnection coordinator, string database, IEnumerable<string> tables, CancellationToken token)
        {
            var locks = new List<string>();
            foreach (string table in tables) locks.Add(SqlEncoding.Identifier(database) + "." + SqlEncoding.Identifier(table) + " READ");
            string previous = coordinator.Query("SELECT @@SESSION.lock_wait_timeout", token).Text(0, 0);
            coordinator.Execute("SET SESSION lock_wait_timeout=" + LockWaitSeconds, token);
            try
            {
                coordinator.Execute("LOCK TABLES " + string.Join(",", locks), token);
                foreach (var c in connections)
                {
                    c.Execute("SET TRANSACTION ISOLATION LEVEL REPEATABLE READ", token);
                    c.Execute("START TRANSACTION WITH CONSISTENT SNAPSHOT", token);
                }
            }
            finally
            {
                // A closed coordinator has already released its locks.
                if (coordinator.IsOpen) { coordinator.Execute("UNLOCK TABLES"); coordinator.Execute("SET SESSION lock_wait_timeout=" + previous); }
            }
        }

        internal void Export(IEnumerable<string> tables, TableReader read, Stream output, Action<string, long> tableCompleted, CancellationToken token)
        {
            var work = new ConcurrentQueue<string>(tables);
            Exception workerFailure = null;
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var free = new BlockingCollection<Block>())
            using (var ready = new BlockingCollection<Block>())
            {
                for (int i = 0; i < connections.Count * 3; i++) free.Add(new Block());
                int running = connections.Count;
                var threads = new List<Thread>();
                bool finished = false;
                try
                {
                    foreach (var connection in connections)
                    {
                        var c = connection;
                        var thread = new Thread(() =>
                        {
                            try { Work(c, work, read, free, ready, stop.Token); }
                            catch (Exception ex)
                            {
                                // Errors after a stop request are consequences of it, not the cause.
                                if (!stop.IsCancellationRequested) Interlocked.CompareExchange(ref workerFailure, ex, null);
                                stop.Cancel();
                            }
                            finally { if (Interlocked.Decrement(ref running) == 0) ready.CompleteAdding(); }
                        }) { IsBackground = true, Name = "MySqlBackup.RawBytes export" };
                        threads.Add(thread); thread.Start();
                    }
                    foreach (var block in ready.GetConsumingEnumerable(stop.Token))
                    {
                        output.Write(block.Data, 0, block.Count);
                        string table = block.CompletedTable; long rows = block.Rows;
                        block.Reset(); free.Add(block);
                        if (table != null) tableCompleted?.Invoke(table, rows);
                    }
                    finished = workerFailure == null && !stop.IsCancellationRequested;
                }
                catch (OperationCanceledException) when (Volatile.Read(ref workerFailure) != null) { }
                finally
                {
                    if (!finished)
                    {
                        stop.Cancel();
                        // Closing the sockets ends reads that are blocked in the server.
                        Dispose();
                    }
                    foreach (var thread in threads) if (thread.IsAlive) thread.Join();
                }
                if (workerFailure != null) ExceptionDispatchInfo.Capture(workerFailure).Throw();
                if (!finished) { token.ThrowIfCancellationRequested(); throw new InvalidOperationException("Parallel export stopped before completion."); }
            }
        }

        static void Work(MySqlConnection connection, ConcurrentQueue<string> work, TableReader read, BlockingCollection<Block> free, BlockingCollection<Block> ready, CancellationToken token)
        {
            var target = new BlockTargetStream(); var sink = new BufferedSink(target);
            sink.StatementEnded = () =>
            {
                if (target.Current.Count < BlockTarget) return;
                ready.Add(target.Current); target.Current = free.Take(token);
            };
            string table;
            while (work.TryDequeue(out table))
            {
                target.Current = free.Take(token);
                long rows = read(connection, table, sink, token);
                sink.Flush();
                target.Current.CompletedTable = table; target.Current.Rows = rows;
                ready.Add(target.Current); target.Current = null;
            }
        }

        public void Dispose() { foreach (var c in connections) try { c.Dispose(); } catch (Exception) { } }
    }
}