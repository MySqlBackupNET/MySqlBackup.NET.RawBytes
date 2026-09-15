using System;
using System.IO;
using System.Text;
using System.Threading;

namespace MySqlBackup.RawBytes
{
    internal sealed class SqlMode
    {
        internal bool NoBackslashEscapes;
        internal bool AnsiQuotes;
        internal void Set(string mode)
        {
            var parts = (mode ?? "").Split(',');
            NoBackslashEscapes = Array.IndexOf(parts, "NO_BACKSLASH_ESCAPES") >= 0;
            AnsiQuotes = Array.IndexOf(parts, "ANSI_QUOTES") >= 0;
        }
    }

    // A byte scanner: statement bodies never become .NET strings. Memory is bounded
    // by MaxStatementBytes plus the read buffer. DELIMITER is client syntax only.
    internal sealed class SqlScriptReader
    {
        readonly ByteInput input;
        readonly int max;
        readonly SqlMode mode;
        readonly CancellationToken token;
        byte[] statement = new byte[4096];
        int count;
        byte[] delimiter = { (byte)';' };
        bool lineStart = true;
        internal SqlScriptReader(Stream stream, int maximum, SqlMode sqlMode, CancellationToken cancellationToken, int readBuffer = 65536)
        {
            if (maximum < 1) throw new ArgumentOutOfRangeException(nameof(maximum));
            input = new ByteInput(stream, readBuffer); max = maximum; mode = sqlMode; token = cancellationToken;
        }

        internal void Read(Action<byte[], int> execute)
        {
            if (input.Peek(0) == 0xEF && input.Peek(1) == 0xBB && input.Peek(2) == 0xBF)
            { input.Read(); input.Read(); input.Read(); }
            if (input.Peek(0) == 0xFF || input.Peek(0) == 0xFE)
                throw new InvalidDataException("SQL input must use UTF-8, not UTF-16.");
            while (input.Peek(0) >= 0)
            {
                token.ThrowIfCancellationRequested();
                int b = input.Peek(0);
                if (lineStart && count == 0 && MatchWord("DELIMITER"))
                { ReadDelimiter(); continue; }
                // Delimiter recognition has precedence, allowing // and other multi-byte tokens.
                if (Matches(delimiter))
                {
                    for (int i = 0; i < delimiter.Length; i++) input.Read();
                    Execute(execute); lineStart = false; continue;
                }
                if (b == '#' || b == '-' && input.Peek(1) == '-' && White(input.Peek(2)))
                {
                    while ((b = input.Read()) >= 0 && b != '\n') { }
                    if (count > 0) Append((byte)'\n');
                    lineStart = true; continue;
                }
                if (b == '/' && input.Peek(1) == '*')
                {
                    bool keep = input.Peek(2) == '!' || input.Peek(2) == '+' || input.Peek(2) == 'M' && input.Peek(3) == '!';
                    if (keep) { Append((byte)input.Read()); Append((byte)input.Read()); }
                    else { input.Read(); input.Read(); }
                    bool closed = false;
                    while ((b = input.Read()) >= 0)
                    {
                        token.ThrowIfCancellationRequested();
                        if (keep) Append((byte)b);
                        if (b == '*' && input.Peek(0) == '/')
                        { b = input.Read(); if (keep) Append((byte)b); closed = true; break; }
                    }
                    if (!closed) throw new InvalidDataException("Unterminated SQL block comment.");
                    if (!keep && count > 0) Append((byte)' ');
                    continue;
                }
                input.Read();
                if (White(b) && count == 0) { if (b == '\n') lineStart = true; continue; }
                lineStart = b == '\n';
                Append((byte)b);
                if (b == '\'' || b == '"' || b == '`')
                {
                    int quote = b;
                    bool identifier = quote == '`' || quote == '"' && mode.AnsiQuotes;
                    bool closed = false;
                    while ((b = input.Read()) >= 0)
                    {
                        token.ThrowIfCancellationRequested(); Append((byte)b);
                        if (b == '\\' && !identifier && !mode.NoBackslashEscapes)
                        {
                            b = input.Read();
                            if (b < 0) throw new InvalidDataException("Unterminated SQL escape.");
                            Append((byte)b); continue;
                        }
                        if (b == quote)
                        {
                            if (input.Peek(0) == quote) { Append((byte)input.Read()); continue; }
                            closed = true; break;
                        }
                    }
                    if (!closed) throw new InvalidDataException("Unterminated SQL quote or identifier.");
                    lineStart = false;
                }
            }
            Execute(execute);
        }

        void Execute(Action<byte[], int> execute)
        {
            while (count > 0 && White(statement[count - 1])) count--;
            if (count > 0) execute(statement, count);
            count = 0;
        }
        void Append(byte b)
        {
            if (count == max) throw new InvalidDataException("SQL statement exceeds MaxStatementBytes.");
            if (count == statement.Length) Array.Resize(ref statement, (int)Math.Min(max, statement.Length * 2L));
            statement[count++] = b;
        }
        bool MatchWord(string word)
        {
            for (int i = 0; i < word.Length; i++)
            {
                int b = input.Peek(i);
                if (b >= 'a' && b <= 'z') b -= 32;
                if (b != word[i]) return false;
            }
            return White(input.Peek(word.Length));
        }
        bool Matches(byte[] bytes)
        {
            for (int i = 0; i < bytes.Length; i++) if (input.Peek(i) != bytes[i]) return false;
            return true;
        }
        void ReadDelimiter()
        {
            for (int i = 0; i < 9; i++) input.Read();
            var text = new StringBuilder();
            int b;
            while ((b = input.Read()) >= 0 && b != '\n')
            {
                if (text.Length > 256) throw new InvalidDataException("Invalid DELIMITER directive.");
                text.Append((char)b);
            }
            string value = text.ToString().Trim();
            if (value.Length == 0 || value.Length > 64) throw new InvalidDataException("Delimiter must contain 1 to 64 ASCII characters.");
            foreach (char c in value)
                if (c <= 32 || c > 126 || c == '\'' || c == '"' || c == '`' || c == '\\')
                    throw new InvalidDataException("Invalid delimiter character.");
            delimiter = Encoding.ASCII.GetBytes(value); lineStart = true;
        }
        static bool White(int b) { return b >= 0 && b <= 32; }

        sealed class ByteInput
        {
            readonly Stream stream;
            readonly byte[] buffer;
            int start, end;
            bool eof;
            internal ByteInput(Stream source, int size)
            {
                if (size < 1) throw new ArgumentOutOfRangeException(nameof(size));
                stream = source; buffer = new byte[Math.Max(128, size)];
            }
            internal int Peek(int lookahead)
            {
                while (end - start <= lookahead && !eof)
                {
                    if (start > 0) { Buffer.BlockCopy(buffer, start, buffer, 0, end - start); end -= start; start = 0; }
                    int n = stream.Read(buffer, end, buffer.Length - end);
                    if (n == 0) eof = true; else end += n;
                }
                return end - start > lookahead ? buffer[start + lookahead] : -1;
            }
            internal int Read() { int b = Peek(0); if (b >= 0) start++; return b; }
        }
    }
}
