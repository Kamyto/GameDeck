using System;
using System.Diagnostics;
using System.IO;

namespace GameDeck
{
    // Diagnostic log, only with --debug or a debug.flag file next to the exe: written there as debug.log
    public static class Log
    {
        public static bool Enabled { get; private set; }
        static string _path;
        static readonly object Lock = new object();
        static readonly Stopwatch Clock = Stopwatch.StartNew();

        public static void Init(string[] args)
        {
            Enabled = Array.Exists(args, a => a.Equals("--debug", StringComparison.OrdinalIgnoreCase))
                      || File.Exists(Path.Combine(AppContext.BaseDirectory, "debug.flag"));
            if (Enabled) _path = Path.Combine(AppContext.BaseDirectory, "debug.log");
        }

        // a new log, written by the instance that keeps running (not by a second launch that only opens its panel)
        public static void Start()
        {
            if (!Enabled) return;
            try { File.WriteAllText(_path, $"Game Deck debug {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n"); } catch { Enabled = false; }
        }

        // memory use, for checking the trims (debug only)
        public static void Mem(string tag)
        {
            if (!Enabled) return;
            using var p = Process.GetCurrentProcess();
            W($"MEM {tag}: managed {GC.GetTotalMemory(false) / 1048576.0:0.0} MB, private {p.PrivateMemorySize64 / 1048576.0:0.0} MB, working set {p.WorkingSet64 / 1048576.0:0.0} MB");
        }

        public static void W(string msg)
        {
            if (!Enabled) return;
            lock (Lock)
            {
                try { File.AppendAllText(_path, $"{Clock.ElapsedMilliseconds,8} [{Environment.CurrentManagedThreadId,2}] {msg}\n"); } catch { }
            }
        }
    }
}
