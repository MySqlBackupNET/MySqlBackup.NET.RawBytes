using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace MySqlBackup.RawBytes.Tests
{
    internal static class Program
    {
        static int Main(string[] args)
        {
            var suite = new Suite();
            bool integration = false;
            foreach (string arg in args)
            {
                if (arg == "--integration") integration = true;
                else { Console.Error.WriteLine("Usage: dotnet run --project tests/MySqlBackup.RawBytes.Tests -f net8.0 -- [--integration]"); return 2; }
            }
            UnitTests.Register(suite);
            if (integration) IntegrationTests.Register(suite);
            else Console.WriteLine("SKIP live MySQL tests (pass --integration and set MYSQL_TEST_* environment variables).");
            return suite.Run();
        }
    }
    internal sealed class Suite
    {
        readonly List<KeyValuePair<string, Action>> tests = new List<KeyValuePair<string, Action>>();
        internal void Add(string name, Action action) { tests.Add(new KeyValuePair<string, Action>(name, action)); }
        internal int Run()
        {
            int failed = 0; var total = Stopwatch.StartNew();
            foreach (var test in tests)
            {
                var timer = Stopwatch.StartNew();
                try { test.Value(); Console.WriteLine("PASS " + test.Key + " (" + timer.ElapsedMilliseconds + " ms)"); }
                catch (Exception ex) { failed++; Console.WriteLine("FAIL " + test.Key + "\n" + ex); }
            }
            Console.WriteLine((tests.Count - failed) + " passed; " + failed + " failed; " + total.ElapsedMilliseconds + " ms.");
            return failed == 0 ? 0 : 1;
        }
    }
    internal static class Check
    {
        internal static void True(bool value, string message = "Assertion failed") { if (!value) throw new Exception(message); }
        internal static void Equal<T>(T expected, T actual)
        { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception("Expected <" + expected + ">, got <" + actual + ">."); }
        internal static void Bytes(byte[] expected, byte[] actual)
        {
            Equal(expected.Length, actual.Length);
            for (int i = 0; i < expected.Length; i++) if (expected[i] != actual[i]) throw new Exception("Byte mismatch at " + i);
        }
        internal static T Throws<T>(Action action) where T : Exception
        {
            try { action(); } catch (T ex) { return ex; }
            throw new Exception("Expected " + typeof(T).Name);
        }
    }
}
