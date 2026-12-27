using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace MySqlBackup.RawBytes
{
    public sealed class ConnectionOptions
    {
        public string Host { get; set; } = "localhost";
        public int Port { get; set; } = 3306;
        public string User { get; set; } = "root";
        public string Password { get; set; } = "";
        public string Database { get; set; }
        /// <summary>Uses certificate-validated TLS; disable only for a trusted transport.</summary>
        public bool UseTls { get; set; } = true;
        /// <summary>Optional SHA-256 pin of the server certificate DER. Replaces OS chain/name validation with exact certificate identity.</summary>
        public string ServerCertificateSha256 { get; set; }
        public string ServerRsaPublicKeyPem { get; set; }
        /// <summary>Explicit opt-in to fetching an unauthenticated RSA key without TLS.</summary>
        public bool AllowPublicKeyRetrieval { get; set; }
        public int TimeoutSeconds { get; set; } = 30;
        public int MaxPacketBytes { get; set; } = 256 * 1024 * 1024;
    }

    /// <summary>Buffered metadata/query result. Exported table data never uses this container.</summary>
    public sealed class QueryResult
    {
        public MySqlColumn[] Columns { get; internal set; } = new MySqlColumn[0];
        public List<byte[][]> Rows { get; } = new List<byte[][]>();
        public string Text(int row, int column) { var b = Rows[row][column]; return b == null ? null : Encoding.UTF8.GetString(b); }
        public int IndexOf(string name)
        {
            for (int i = 0; i < Columns.Length; i++)
                if (string.Equals(Columns[i].Name, name, StringComparison.OrdinalIgnoreCase)) return i;
            throw new InvalidDataException("Missing metadata column: " + name);
        }
    }

    /// <summary>A synchronous, single-operation MySQL text-protocol connection.</summary>
    public sealed class MySqlConnection : IDisposable
    {
        const uint Protocol41 = 0x200, Ssl = 0x800, Secure = 0x8000, PluginAuth = 0x80000;
        const ushort MoreResults = 8;
        TcpClient client;
        PacketIO wire;
        int busy;
        bool disposed;
        public string ServerVersion { get; private set; }
        public bool IsOpen => wire != null && !disposed;
        public ushort ServerStatus { get; private set; }
        public ushort WarningCount { get; private set; }
        public int MaxPacketBytes { get; private set; }

        public static MySqlConnection Open(ConnectionOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (options.TimeoutSeconds <= 0 || options.TimeoutSeconds > int.MaxValue / 1000 || options.MaxPacketBytes < 1024)
                throw new ArgumentOutOfRangeException(nameof(options));
            var conn = new MySqlConnection();
            try { conn.Connect(options); return conn; }
            catch { conn.Dispose(); throw; }
        }

        void Connect(ConnectionOptions o)
        {
            MaxPacketBytes = o.MaxPacketBytes;
            client = new TcpClient { NoDelay = true, ReceiveTimeout = o.TimeoutSeconds * 1000, SendTimeout = o.TimeoutSeconds * 1000 };
            var task = client.ConnectAsync(o.Host, o.Port);
            if (!task.Wait(o.TimeoutSeconds * 1000)) throw new TimeoutException("MySQL connection timed out.");
            task.GetAwaiter().GetResult();
            wire = new PacketIO(client.GetStream(), o.MaxPacketBytes);
            wire.Read(default(CancellationToken));
            MySqlServerException.Check(wire.Buffer, wire.Length);
            var r = new Cursor(wire.Buffer, wire.Length);
            if (r.Byte() != 10) throw new NotSupportedException("Only MySQL protocol v10 is supported.");
            ServerVersion = r.ZeroText(); r.U32(); byte[] seed1 = r.Bytes(8); r.Skip(1);
            uint caps = r.U16(); r.Byte(); ServerStatus = r.U16(); caps |= (uint)r.U16() << 16;
            int authLength = r.Byte(); r.Skip(10);
            if ((caps & (Protocol41 | Secure | PluginAuth)) != (Protocol41 | Secure | PluginAuth))
                throw new NotSupportedException("Server must support protocol 4.1 and plugin authentication.");
            byte[] seed2 = r.Bytes(Math.Max(13, authLength - 8));
            byte[] seed = new byte[20]; Buffer.BlockCopy(seed1, 0, seed, 0, 8); Buffer.BlockCopy(seed2, 0, seed, 8, 12);
            string plugin = r.Position < r.End ? r.ZeroText() : "mysql_native_password";
            // Deliberately use classic EOF framing. MULTI_RESULTS permits draining CALL responses.
            uint flags = (1u | 4u | Protocol41 | 0x2000u | Secure | PluginAuth | 0x20000u) & caps;
            if (!string.IsNullOrEmpty(o.Database)) flags |= 8;
            if (o.UseTls)
            {
                if ((caps & Ssl) == 0) throw new AuthenticationException("Server does not support TLS.");
                flags |= Ssl;
                // Plaintext received past the greeting must never be treated as post-TLS data.
                if (wire.HasBufferedInput) throw new InvalidDataException("Unexpected data before TLS negotiation.");
                byte[] request = HandshakePrefix(flags, o.MaxPacketBytes);
                wire.Write(request, 0, request.Length, default(CancellationToken));
                string pin = o.ServerCertificateSha256?.Replace(":", "").ToUpperInvariant();
                if (pin != null && (pin.Length != 64 || !System.Text.RegularExpressions.Regex.IsMatch(pin, "\\A[0-9A-F]{64}\\z")))
                    throw new ArgumentException("ServerCertificateSha256 must be a 64-digit SHA-256 hex value.");
                var tls = pin == null ? new SslStream(wire.Stream, false) : new SslStream(wire.Stream, false,
                    (sender, certificate, chain, errors) => {
                        if (certificate == null) return false;
                        using (var sha = SHA256.Create())
                            return BitConverter.ToString(sha.ComputeHash(certificate.GetRawCertData())).Replace("-", "") == pin;
                    });
                wire.Stream = tls;
                tls.ReadTimeout = tls.WriteTimeout = o.TimeoutSeconds * 1000;
                tls.AuthenticateAsClient(o.Host); // Default OS trust chain and hostname validation.
            }
            using (var response = new MemoryStream())
            {
                byte[] prefix = HandshakePrefix(flags, o.MaxPacketBytes); response.Write(prefix, 0, prefix.Length);
                Zero(response, o.User);
                byte[] auth = Authentication.Scramble(plugin, o.Password, seed);
                response.WriteByte((byte)auth.Length); response.Write(auth, 0, auth.Length);
                if (!string.IsNullOrEmpty(o.Database)) Zero(response, o.Database);
                Zero(response, plugin);
                byte[] b = response.ToArray(); wire.Write(b, 0, b.Length, default(CancellationToken));
            }
            for (int step = 0; step < 12; step++)
            {
                wire.Read(default(CancellationToken)); MySqlServerException.Check(wire.Buffer, wire.Length);
                r = new Cursor(wire.Buffer, wire.Length); byte marker = r.Byte();
                if (marker == 0) { ReadOk(); return; }
                if (marker == 254)
                {
                    plugin = r.ZeroText(); seed = r.Bytes(r.End - r.Position);
                    if (seed.Length > 20 && seed[seed.Length - 1] == 0) Array.Resize(ref seed, seed.Length - 1);
                    byte[] auth = Authentication.Scramble(plugin, o.Password, seed);
                    wire.Write(auth, 0, auth.Length, default(CancellationToken)); continue;
                }
                if (marker == 1 && plugin == "caching_sha2_password")
                {
                    byte status = r.Byte();
                    if (status == 3) continue;
                    if (status == 4)
                    {
                        byte[] auth;
                        if (o.UseTls) auth = Encoding.UTF8.GetBytes(o.Password + "\0");
                        else
                        {
                            string pem = o.ServerRsaPublicKeyPem;
                            if (string.IsNullOrEmpty(pem))
                            {
                                if (!o.AllowPublicKeyRetrieval) throw new AuthenticationException("Full authentication needs TLS, a pinned RSA key, or AllowPublicKeyRetrieval.");
                                wire.Write(new byte[] { 2 }, 0, 1, default(CancellationToken)); wire.Read(default(CancellationToken));
                                MySqlServerException.Check(wire.Buffer, wire.Length);
                                if (wire.Buffer[0] != 1) throw new InvalidDataException("Expected authentication public key.");
                                pem = Encoding.ASCII.GetString(wire.Buffer, 1, wire.Length - 1).TrimEnd('\0');
                            }
                            auth = Authentication.Encrypt(o.Password, seed, pem);
                        }
                        wire.Write(auth, 0, auth.Length, default(CancellationToken)); continue;
                    }
                }
                throw new AuthenticationException("Unexpected authentication response.");
            }
            throw new AuthenticationException("Too many authentication exchanges.");
        }

        static byte[] HandshakePrefix(uint flags, int max)
        {
            byte[] b = new byte[32];
            for (int i = 0; i < 4; i++) { b[i] = (byte)(flags >> (8 * i)); b[4 + i] = (byte)(max >> (8 * i)); }
            b[8] = 45; // utf8mb4_general_ci, also understood by MySQL 5.7 and MariaDB.
            return b;
        }
        static void Zero(Stream s, string value)
        {
            if (value == null || value.IndexOf('\0') >= 0) throw new ArgumentException("Invalid handshake string.");
            byte[] b = Encoding.UTF8.GetBytes(value); s.Write(b, 0, b.Length); s.WriteByte(0);
        }

        public QueryResult Query(string sql, CancellationToken cancellationToken = default(CancellationToken))
        {
            var result = new QueryResult();
            bool found = false;
            QueryRows(sql, c => {
                if (found) throw new NotSupportedException("Query returns one result set. Use Execute to drain multi-result commands.");
                found = true; result.Columns = c;
            }, (b, starts, lengths) =>
            {
                var row = new byte[lengths.Length][];
                for (int i = 0; i < row.Length; i++) if (lengths[i] >= 0)
                { row[i] = new byte[lengths[i]]; Buffer.BlockCopy(b, starts[i], row[i], 0, lengths[i]); }
                result.Rows.Add(row);
            }, cancellationToken);
            return result;
        }

        public void Execute(string sql, CancellationToken cancellationToken = default(CancellationToken))
        { QueryRows(sql, null, null, cancellationToken); }

        internal void QueryRows(string sql, Action<MySqlColumn[]> columns, Action<byte[], int[], int[]> row, CancellationToken token)
        {
            if (sql == null) throw new ArgumentNullException(nameof(sql));
            byte[] bytes = Encoding.UTF8.GetBytes(sql);
            Command(bytes, bytes.Length, columns, row, token);
        }

        internal void Command(byte[] sql, int count, Action<MySqlColumn[]> columns, Action<byte[], int[], int[]> row, CancellationToken token)
        {
            if (!IsOpen) throw new InvalidOperationException("Connection is closed.");
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) throw new InvalidOperationException("Concurrent or reentrant commands are not supported.");
            try { Send(sql, count, token); Receive(columns, row, token); }
            catch (MySqlServerException) { throw; } // ERR ends the command; the connection remains synchronized.
            catch { Dispose(); throw; } // Never reuse a connection with an unread response.
            finally { Volatile.Write(ref busy, 0); }
        }

        // Restore overlap: the connection stays busy between BeginCommand and EndCommand.
        internal void BeginCommand(byte[] sql, int count, CancellationToken token)
        {
            if (!IsOpen) throw new InvalidOperationException("Connection is closed.");
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) throw new InvalidOperationException("Concurrent or reentrant commands are not supported.");
            try { Send(sql, count, token); }
            catch { Dispose(); Volatile.Write(ref busy, 0); throw; }
        }
        internal void EndCommand(CancellationToken token)
        {
            try { Receive(null, null, token); }
            catch (MySqlServerException) { throw; }
            catch { Dispose(); throw; }
            finally { Volatile.Write(ref busy, 0); }
        }

        byte[] commandBuffer = new byte[4096];
        void Send(byte[] sql, int count, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (count >= MaxPacketBytes) throw new InvalidDataException("Statement exceeds MaxPacketBytes.");
            // Reused for ordinary statements; exceptional sizes are not retained.
            byte[] command = commandBuffer;
            if (command.Length < count + 1)
            {
                // Statements of similar size vary slightly; headroom avoids reallocating for each new maximum.
                bool keep = count < 4 * 1024 * 1024;
                command = new byte[keep ? count + 1 + count / 4 : count + 1];
                if (keep) commandBuffer = command;
            }
            command[0] = 3; Buffer.BlockCopy(sql, 0, command, 1, count);
            wire.Sequence = 0; wire.Write(command, 0, count + 1, token);
        }
        void Receive(Action<MySqlColumn[]> columns, Action<byte[], int[], int[]> row, CancellationToken token)
        {
            do
            {
                wire.Read(token); MySqlServerException.Check(wire.Buffer, wire.Length);
                if (wire.Buffer[0] == 0) { ReadOk(); continue; }
                if (wire.Buffer[0] == 251) throw new NotSupportedException("LOCAL INFILE is not supported.");
                var r = new Cursor(wire.Buffer, wire.Length); ulong countCols = r.Len();
                if (countCols == 0 || countCols > 65535) throw new InvalidDataException("Invalid column count.");
                var cols = new MySqlColumn[(int)countCols];
                for (int i = 0; i < cols.Length; i++)
                { wire.Read(token); MySqlServerException.Check(wire.Buffer, wire.Length); cols[i] = MySqlColumn.Parse(wire.Buffer, wire.Length); }
                wire.Read(token); ReadEof(); columns?.Invoke(cols);
                var starts = new int[cols.Length]; var lengths = new int[cols.Length];
                while (true)
                {
                    wire.Read(token); MySqlServerException.Check(wire.Buffer, wire.Length);
                    if (wire.Buffer[0] == 254 && wire.Length < 9) { ReadEof(); break; }
                    r = new Cursor(wire.Buffer, wire.Length);
                    for (int i = 0; i < cols.Length; i++) lengths[i] = r.Cell(out starts[i]);
                    if (r.Position != r.End) throw new InvalidDataException("Trailing row bytes.");
                    row?.Invoke(wire.Buffer, starts, lengths);
                }
            } while ((ServerStatus & MoreResults) != 0);
        }
        void ReadOk()
        {
            var r = new Cursor(wire.Buffer, wire.Length); r.Byte(); r.Len(); r.Len();
            ServerStatus = r.U16(); WarningCount = r.U16();
        }
        void ReadEof()
        {
            MySqlServerException.Check(wire.Buffer, wire.Length);
            if (wire.Length != 5 || wire.Buffer[0] != 254) throw new InvalidDataException("Expected EOF packet.");
            var r = new Cursor(wire.Buffer, wire.Length); r.Byte(); WarningCount = r.U16(); ServerStatus = r.U16();
        }
        public void Dispose()
        {
            disposed = true;
            try { wire?.Stream.Dispose(); } finally { client?.Close(); wire = null; }
        }
    }
}
