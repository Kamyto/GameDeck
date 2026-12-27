using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace GameDeck
{
    // Holds the game library and the operations the UI needs
    public static class Library
    {
        public static LibraryData Data { get; private set; }
        public static bool Scanning { get; private set; }
        public static DateTime LastScan { get; private set; }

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
            foreach (var g in Data.Games) g.IsFavorite = Data.Favorites.Contains(g.Id);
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
            try
            {
                ScanStateChanged?.Invoke();
                Scanners.ResetCache();
                var scanned = await Task.Run(() =>
                {
                    var t = System.Threading.Thread.CurrentThread;
                    var prio = t.Priority;
                    t.Priority = System.Threading.ThreadPriority.BelowNormal;   // background work stays in the background
                    try { return Scanners.ScanAll(); }
                    finally { Scanners.ResetCache(); t.Priority = prio; }   // the list of installed programs is needed only here
                });
                Data.Games = Storage.Merge(Data.Games, scanned, Scanners.Failed);
                ApplyUserData();
                Save();
            }
            catch (Exception ex) { Log.W("Scan: " + ex); }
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
        static readonly System.Threading.Timer _steamTimer = new(_ => RefreshSteamPlayed());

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

        static readonly System.Threading.SemaphoreSlim _coverRun = new(1, 1);

        public static async Task FetchCoversAsync()
        {
            await _coverRun.WaitAsync();   // one run at a time: two together would download the same covers twice
            try
            {
                var key = Data.Settings.SteamGridDbKey;
                if (string.IsNullOrWhiteSpace(key)) return;
                var missing = Visible().Where(g => !g.NoCoverFound && (string.IsNullOrEmpty(g.CoverPath) || !File.Exists(g.CoverPath))).ToList();
                if (missing.Count == 0) return;
                int done = 0;
                await Covers.FetchMissing(missing, key.Trim(), (g, path) =>
                {
                    if (g.CustomCover && File.Exists(g.CoverPath)) return;   // chosen by hand while this one was coming
                    if (path == null) g.NoCoverFound = true;
                    else { ThumbCache.Invalidate(path); g.CoverPath = path; }
                    if (++done % 10 == 0) Save();   // if the PC is turned off meanwhile, these aren't downloaded again
                });
                Save();
            }
            finally { _coverRun.Release(); }
        }

        // The new name stays over scans. gameId: the game of SteamGridDB it was taken from, or null for a name of one's own
        public static void Rename(Game g, string name, string gameId)
        {
            var original = g.OriginalName ?? g.Name;
            g.OriginalName = name == original ? null : original;
            g.CoverGameId = gameId;
            g.NoCoverFound = false;
            g.Rename(name);
            Save();
            Changed?.Invoke();
            if (!g.CustomCover) _ = RenewCoverAsync(g, g.OriginalName == null);
        }

        // Looks for the cover again after a rename. Without another one the game keeps the one it has,
        // but back to its first name (original) it must not keep the cover of another game
        static async Task RenewCoverAsync(Game g, bool original)
        {
            await _coverRun.WaitAsync();
            try
            {
                // Steam games are known by their number, not by name: their own cover is always the right one
                var path = g.CoverGameId == null ? Scanners.SteamOfficialCover(g.SteamAppId) : null;
                var key = Data.Settings.SteamGridDbKey;
                if (path == null && !string.IsNullOrWhiteSpace(key)) path = await Covers.FetchOne(g, key.Trim());
                if (g.CustomCover) return;             // chosen by hand meanwhile
                var old = g.CoverPath;
                bool searched = path != null || !string.IsNullOrWhiteSpace(key);
                if (path == null && searched) g.NoCoverFound = original || !File.Exists(old ?? "");
                if (path != null || (original && searched))
                {
                    ThumbCache.Invalidate(path);
                    g.CoverPath = path;
                    DropCover(old, path);
                }
                Save();
            }
            catch { /* no connection: a game without a cover is looked for again the next time */ }
            finally { _coverRun.Release(); }
        }

        // Deletes a downloaded cover that nothing shows any more (never Steam's own files)
        public static void DropCover(string old, string now = null)
        {
            if (old == null || old.Equals(now, StringComparison.OrdinalIgnoreCase) || !old.StartsWith(Storage.CoverDir + "\\", StringComparison.OrdinalIgnoreCase)) return;
            ThumbCache.Invalidate(old);
            try { File.Delete(old); } catch { }
        }

        // Without keeping the interface waiting: Windows can take a while to start a program
        // (antivirus, a disk that is asleep, a store that isn't running)
        public static async Task LaunchAsync(Game g)
        {
            Native.AllowForeground();          // the game can come to the front even if the panel is gone by then
            await Task.Run(() => Start(g));
            g.LastPlayed = DateTime.Now;
            Save();
            Changed?.Invoke();
        }

        static void Start(Game g)
        {
            ProcessStartInfo psi;
            if (g.Launch.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                psi = new ProcessStartInfo("explorer.exe", $"\"{g.Launch}\"");
            else if (File.Exists(g.Launch))
                psi = new ProcessStartInfo(g.Launch)
                {
                    Arguments = g.Args ?? "",
                    WorkingDirectory = !string.IsNullOrEmpty(g.WorkDir) && Directory.Exists(g.WorkDir) ? g.WorkDir : Path.GetDirectoryName(g.Launch),
                    UseShellExecute = true
                };
            else
                psi = new ProcessStartInfo(g.Launch) { Arguments = g.Args ?? "", UseShellExecute = true };
            using var started = Process.Start(psi);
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
            Data.Favorites.Remove(g.Id);
            Data.Hidden.Remove(g.Id);
            Save();
            Changed?.Invoke();
            DropCover(g.CoverPath);
            if (!string.IsNullOrEmpty(g.IconPath)) try { File.Delete(g.IconPath); } catch { }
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
    }
}
