using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace GameDeck
{
    // Holds the game library and the operations the UI needs
    public static class Library
    {
        public static LibraryData Data { get; private set; }
        public static bool Scanning { get; private set; }
        public static DateTime LastScan { get; private set; }
        public static string LastLog { get; private set; } = "";

        public static event Action Changed;          // list content changed
        public static event Action ScanStateChanged; // scanning started/finished

        public static void Load()
        {
            Data = Storage.Load();
            ApplyUserData();
        }

        public static void Save() => Storage.Save(Data);

        static void ApplyUserData()
        {
            foreach (var g in Data.Games)
            {
                g.IsFavorite = Data.Favorites.Contains(g.Id);
            }
        }

        public static IEnumerable<Game> Visible() =>
            Data.Games.Where(g => Data.Settings.ShowHidden || !Data.Hidden.Contains(g.Id));

        // Last played first; never played after, newest install first
        public static IEnumerable<Game> Ordered(IEnumerable<Game> games) =>
            games.OrderByDescending(g => g.LastPlayed)
                 .ThenByDescending(g => g.InstalledAt)
                 .ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase);

        public static async Task ScanAsync()
        {
            if (Scanning) return;
            Scanning = true;
            ScanStateChanged?.Invoke();
            var log = new List<string>();
            try
            {
                Scanners.ResetCache();
                var scanned = await Task.Run(() =>
                {
                    var t = System.Threading.Thread.CurrentThread;
                    var prio = t.Priority;
                    t.Priority = System.Threading.ThreadPriority.BelowNormal;   // background work stays in the background
                    try { return Scanners.ScanAll(s => { lock (log) log.Add(s); }); }
                    finally { t.Priority = prio; }
                });
                Data.Games = Storage.Merge(Data.Games, scanned);
                ApplyUserData();
                Save();
            }
            catch (Exception ex) { log.Add("error: " + ex.Message); }
            LastLog = string.Join("\n", log);
            LastScan = DateTime.Now;
            Scanning = false;
            ScanStateChanged?.Invoke();
            Changed?.Invoke();
            PreloadThumbs();
            await FetchCoversAsync();
        }

        // ---- Steam "last played": Steam rewrites localconfig.vdf when games are played, so the order
        // follows without a rescan. Watching a file costs nothing until it changes. ----
        static readonly List<FileSystemWatcher> _steamWatch = new();
        static System.Threading.Timer _steamTimer;

        public static void WatchSteam()
        {
            if (_steamWatch.Count > 0) return;
            try
            {
                foreach (var f in Scanners.SteamLocalConfigs(Scanners.SteamRoot()))
                {
                    var w = new FileSystemWatcher(Path.GetDirectoryName(f), "localconfig.vdf")
                    { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName };
                    w.Changed += SteamConfigChanged;
                    w.Created += SteamConfigChanged;
                    w.Renamed += SteamConfigChanged;
                    w.EnableRaisingEvents = true;
                    _steamWatch.Add(w);
                }
            }
            catch { }
        }

        static void SteamConfigChanged(object sender, FileSystemEventArgs e)
        {
            _steamTimer ??= new System.Threading.Timer(_ => RefreshSteamPlayed());
            _steamTimer.Change(5000, System.Threading.Timeout.Infinite);   // Steam writes in bursts: read once it's done
        }

        static void RefreshSteamPlayed()
        {
            Dictionary<string, DateTime> played;
            var t = System.Threading.Thread.CurrentThread;
            var prio = t.Priority;
            t.Priority = System.Threading.ThreadPriority.BelowNormal;
            try { played = Scanners.SteamLastPlayed(Scanners.SteamRoot()); }
            catch { return; }
            finally { t.Priority = prio; }
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                bool changed = false;
                foreach (var g in Data.Games)
                    if (g.Store == "Steam" && g.SteamAppId != null && played.TryGetValue(g.SteamAppId, out var when) && when > g.LastPlayed)
                    {
                        g.LastPlayed = when;
                        changed = true;
                    }
                if (Log.Enabled) Log.W($"Steam last played re-read: changed={changed}");
                if (!changed) return;
                Save();
                Changed?.Invoke();
            }));
        }

        public static async Task FetchCoversAsync()
        {
            var key = Data.Settings.SteamGridDbKey;
            if (string.IsNullOrWhiteSpace(key)) return;
            var missing = Visible().Where(g => !g.NoCoverFound && (string.IsNullOrEmpty(g.CoverPath) || !File.Exists(g.CoverPath))).ToList();
            if (missing.Count == 0) return;
            await Covers.FetchMissing(missing, key, (g, path) =>
            {
                if (path == null) g.NoCoverFound = true;
                else { ThumbCache.Invalidate(path); g.CoverPath = path; }
            });
            Save();
        }

        public static void Launch(Game g)
        {
            ProcessStartInfo psi;
            if (g.Launch.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                psi = new ProcessStartInfo("explorer.exe", g.Launch);
            else if (File.Exists(g.Launch))
                psi = new ProcessStartInfo(g.Launch)
                {
                    Arguments = g.Args ?? "",
                    WorkingDirectory = !string.IsNullOrEmpty(g.WorkDir) && Directory.Exists(g.WorkDir) ? g.WorkDir : Path.GetDirectoryName(g.Launch),
                    UseShellExecute = true
                };
            else
                psi = new ProcessStartInfo(g.Launch) { Arguments = g.Args ?? "", UseShellExecute = true };
            Process.Start(psi);
            g.LastPlayed = DateTime.Now;
            Save();
            Changed?.Invoke();
        }

        public static void ToggleFavorite(Game g)
        {
            if (Data.Favorites.Remove(g.Id)) g.IsFavorite = false;
            else { Data.Favorites.Add(g.Id); g.IsFavorite = true; }
            Save();
            Changed?.Invoke();
        }

        public static void ToggleHidden(Game g)
        {
            if (!Data.Hidden.Remove(g.Id)) Data.Hidden.Add(g.Id);
            Save();
            Changed?.Invoke();
        }

        public static void AddManual(Game g)
        {
            g.InstalledAt = DateTime.Now;
            Data.Games.Add(g);
            Save();
            Changed?.Invoke();
            _ = FetchCoversAsync();
        }

        public static void Remove(Game g)
        {
            Data.Games.Remove(g);
            Save();
            Changed?.Invoke();
        }

        public static void NotifyChanged() => Changed?.Invoke();

        // Decode in background the covers of the library in display order (favorites first screens too),
        // so scrolling never waits for a cover
        public static void PreloadThumbs()
        {
            var v = Ordered(Visible()).ToList();
            var first = v.Where(g => g.IsFavorite).Take(12).Concat(v).Take(ThumbCache.MaxEntries);
            ThumbCache.Preload(first.Select(g => g.CoverPath).Where(p => !string.IsNullOrEmpty(p)).Distinct());
        }

        // "Start with Windows" was removed (the exe goes in the Startup folder instead):
        // the old sign-in entry is deleted so it can't start a second, older copy
        public static void RemoveOldStartupEntry()
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
                if (k?.GetValue("OneLauncher") != null) k.DeleteValue("OneLauncher", false);   // left by the old OneLauncher
            }
            catch { }
        }
    }
}
