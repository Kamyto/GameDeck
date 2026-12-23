using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GameDeck
{
    // Reads the local data each store keeps about installed games.
    public static class Scanners
    {
        public static List<Game> ScanAll(Action<string> log)
        {
            var all = new List<Game>();
            void Run(string name, Func<IEnumerable<Game>> f)
            {
                try
                {
                    var list = f().ToList();
                    all.AddRange(list);
                    log?.Invoke($"{name}: {list.Count}");
                }
                catch (Exception ex) { log?.Invoke($"{name}: error {ex.Message}"); }
            }
            Run("Steam", Steam);
            Run("Epic", Epic);
            Run("GOG", Gog);
            Run("Ubisoft", Ubisoft);
            Run("EA", Ea);
            Run("Battle.net", BattleNet);
            Run("Xbox", Xbox);
            foreach (var g in all) g.InstalledAt = InstallTime(g);
            return all;
        }

        // ---------------- Steam ----------------
        // Registry -> Steam folder -> libraryfolders.vdf (all libraries) -> appmanifest_*.acf (one per game)
        public static string SteamRoot()
        {
            var root = RegStr(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath")
                       ?? RegStr(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");
            return root?.Replace('/', '\\');
        }

        static IEnumerable<Game> Steam()
        {
            var root = SteamRoot();
            if (root == null) yield break;
            var played = SteamLastPlayed(root);

            var libs = new List<string> { root };
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdf))
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    libs.Add(m.Groups[1].Value.Replace("\\\\", "\\"));

            var skipIds = new HashSet<string> { "228980", "1070560", "1391110", "1628350", "1493710", "2180100" }; // redistributables / runtimes
            foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var apps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(apps)) continue;
                foreach (var acf in Directory.GetFiles(apps, "appmanifest_*.acf"))
                {
                    string text;
                    try { text = File.ReadAllText(acf); } catch { continue; }
                    var id = AcfVal(text, "appid");
                    var name = AcfVal(text, "name");
                    if (id == null || name == null || skipIds.Contains(id)) continue;
                    if (name.StartsWith("Proton", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("Steamworks", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase)) continue;
                    yield return new Game
                    {
                        Id = "steam:" + id,
                        Name = name,
                        Store = "Steam",
                        Launch = "steam://rungameid/" + id,
                        InstallDir = Path.Combine(apps, "common", AcfVal(text, "installdir") ?? ""),
                        SteamAppId = id,
                        CoverPath = SteamLocalCover(root, id),
                        LastPlayed = played.TryGetValue(id, out var lp) ? lp : default
                    };
                }
            }
        }

        // When each game was last played according to Steam itself (also when started from Steam, not from here):
        // userdata\<account>\config\localconfig.vdf, UserLocalConfigStore > Software > Valve > Steam > apps > <appid> > LastPlayed
        public static Dictionary<string, DateTime> SteamLastPlayed(string root)
        {
            var result = new Dictionary<string, DateTime>();
            foreach (var file in SteamLocalConfigs(root))
            {
                string text;
                try { text = File.ReadAllText(file); } catch { continue; }
                ReadLastPlayed(text, result);
            }
            return result;
        }

        public static IEnumerable<string> SteamLocalConfigs(string root)
        {
            var ud = Path.Combine(root ?? "", "userdata");
            if (!Directory.Exists(ud)) yield break;
            foreach (var user in Directory.GetDirectories(ud))
            {
                var f = Path.Combine(user, "config", "localconfig.vdf");
                if (File.Exists(f)) yield return f;
            }
        }

        // Minimal reader for Steam's text format ("key" "value" / "key" { ... }); keeps the newest date per game
        static void ReadLastPlayed(string t, Dictionary<string, DateTime> into)
        {
            var path = new List<string>();
            string key = null;
            int i = 0, n = t.Length;
            while (i < n)
            {
                char c = t[i];
                if (c == '"')
                {
                    int start = ++i;
                    bool escaped = false;
                    while (i < n && t[i] != '"') { if (t[i] == '\\') { escaped = true; i++; } i++; }
                    var s = t.Substring(start, Math.Min(i, n) - start);
                    if (escaped) s = s.Replace("\\\\", "\\").Replace("\\\"", "\"");
                    i++;
                    if (key == null) { key = s; continue; }
                    if (path.Count == 6 && key.Equals("LastPlayed", StringComparison.OrdinalIgnoreCase)
                        && path[4].Equals("apps", StringComparison.OrdinalIgnoreCase) && path[3].Equals("Steam", StringComparison.OrdinalIgnoreCase)
                        && long.TryParse(s, out long unix) && unix > 0)
                    {
                        var when = DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime;
                        if (!into.TryGetValue(path[5], out var old) || when > old) into[path[5]] = when;
                    }
                    key = null;
                }
                else if (c == '{') { path.Add(key ?? ""); key = null; i++; }
                else if (c == '}') { if (path.Count > 0) path.RemoveAt(path.Count - 1); key = null; i++; }
                else if (c == '/' && i + 1 < n && t[i + 1] == '/') { while (i < n && t[i] != '\n') i++; }
                else i++;
            }
        }

        static string AcfVal(string text, string key)
        {
            var m = Regex.Match(text, "\"" + key + "\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        // The official vertical cover Steam keeps on this PC for a game (null if not there)
        public static string SteamOfficialCover(string appId)
        {
            if (string.IsNullOrEmpty(appId)) return null;
            var root = RegStr(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath")
                       ?? RegStr(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");
            return string.IsNullOrEmpty(root) ? null : SteamLocalCover(root.Replace('/', '\\'), appId);
        }

        // Steam keeps vertical covers in appcache\librarycache (old and new layouts)
        static string SteamLocalCover(string root, string id)
        {
            try
            {
                var lc = Path.Combine(root, "appcache", "librarycache");
                var old = Path.Combine(lc, id + "_library_600x900.jpg");
                if (File.Exists(old)) return old;
                var dir = Path.Combine(lc, id);
                if (Directory.Exists(dir))
                    return Directory.GetFiles(dir, "library_600x900*.jpg", SearchOption.AllDirectories).FirstOrDefault()
                        ?? Directory.GetFiles(dir, "library_capsule*.jpg", SearchOption.AllDirectories).FirstOrDefault();   // newer Steam clients
            }
            catch { }
            return null;
        }

        // ---------------- Epic ----------------
        // One JSON .item file per installed game in ProgramData\Epic\EpicGamesLauncher\Data\Manifests
        static IEnumerable<Game> Epic()
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                                   @"Epic\EpicGamesLauncher\Data\Manifests");
            if (!Directory.Exists(dir)) yield break;
            foreach (var file in Directory.GetFiles(dir, "*.item"))
            {
                Game g = null;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var r = doc.RootElement;
                    string S(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    var app = S("AppName");
                    var main = S("MainGameAppName");
                    var loc = S("InstallLocation");
                    if (app == null || (main != null && main != app)) continue;      // DLC
                    if (r.TryGetProperty("AppCategories", out var cats) && cats.ValueKind == JsonValueKind.Array)
                    {
                        var c = cats.EnumerateArray().Select(x => x.GetString()).ToList();
                        if (!c.Contains("games") || c.Contains("addons") || c.Contains("plugins")) continue;
                    }
                    if (loc == null || !Directory.Exists(loc)) continue;
                    var ns = S("CatalogNamespace") ?? "";
                    var item = S("CatalogItemId") ?? "";
                    g = new Game
                    {
                        Id = "epic:" + app,
                        Name = S("DisplayName") ?? app,
                        Store = "Epic",
                        Launch = $"com.epicgames.launcher://apps/{Uri.EscapeDataString(ns)}%3A{Uri.EscapeDataString(item)}%3A{Uri.EscapeDataString(app)}?action=launch&silent=true",
                        InstallDir = loc
                    };
                }
                catch { }
                if (g != null) yield return g;
            }
        }

        // ---------------- GOG ----------------
        // HKLM\SOFTWARE\WOW6432Node\GOG.com\Games\<id>
        static IEnumerable<Game> Gog()
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
            if (key == null) yield break;
            var galaxyDir = RegStr(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\GOG.com\GalaxyClient\paths", "client");
            var galaxy = galaxyDir != null ? Path.Combine(galaxyDir, "GalaxyClient.exe") : null;
            if (galaxy != null && !File.Exists(galaxy)) galaxy = null;

            foreach (var sub in key.GetSubKeyNames())
            {
                using var k = key.OpenSubKey(sub);
                if (k == null) continue;
                var depends = k.GetValue("dependsOn") as string;
                if (!string.IsNullOrWhiteSpace(depends)) continue;                  // DLC
                var path = k.GetValue("path") as string;
                var exe = k.GetValue("exe") as string;
                if (string.IsNullOrEmpty(exe) && path != null && k.GetValue("exeFile") is string ef) exe = Path.Combine(path, ef);
                if (path == null || !Directory.Exists(path)) continue;
                var id = (k.GetValue("gameID") as string) ?? sub;
                var g = new Game
                {
                    Id = "gog:" + id,
                    Name = (k.GetValue("gameName") as string) ?? new DirectoryInfo(path).Name,
                    Store = "GOG",
                    InstallDir = path
                };
                if (galaxy != null)
                {
                    g.Launch = galaxy;
                    g.Args = $"/command=runGame /gameId={id} /path=\"{path}\"";
                    g.WorkDir = galaxyDir;
                }
                else
                {
                    g.Launch = exe;
                    g.Args = k.GetValue("launchParam") as string;
                    g.WorkDir = (k.GetValue("workingDir") as string) ?? path;
                }
                if (string.IsNullOrEmpty(g.Launch)) continue;
                yield return g;
            }
        }

        // ---------------- Ubisoft ----------------
        // HKLM\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\<id>  -> uplay://launch/<id>/0
        static IEnumerable<Game> Ubisoft()
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs");
            if (key == null) yield break;
            var uninstall = UninstallEntries();
            foreach (var id in key.GetSubKeyNames())
            {
                using var k = key.OpenSubKey(id);
                var dir = (k?.GetValue("InstallDir") as string)?.Replace('/', '\\');
                if (dir == null || !Directory.Exists(dir)) continue;
                var name = uninstall.FirstOrDefault(u => u.Key.Equals("Uplay Install " + id, StringComparison.OrdinalIgnoreCase))?.Name
                           ?? new DirectoryInfo(dir.TrimEnd('\\')).Name;
                yield return new Game
                {
                    Id = "ubi:" + id,
                    Name = name,
                    Store = "Ubisoft",
                    Launch = $"uplay://launch/{id}/0",
                    InstallDir = dir
                };
            }
        }

        // ---------------- EA app ----------------
        // EA data is encrypted: use "installed programs" entries + __Installer\installerdata.xml for the content id
        static IEnumerable<Game> Ea()
        {
            var launchers = new[] { "EA app", "EA", "Origin", "EA Desktop" };
            foreach (var u in UninstallEntries())
            {
                var pub = u.Publisher ?? "";
                var un = u.Uninstall ?? "";
                bool isEa = pub.Contains("Electronic Arts", StringComparison.OrdinalIgnoreCase) ||
                            un.Contains("EAInstaller", StringComparison.OrdinalIgnoreCase) ||
                            un.Contains("EA Desktop", StringComparison.OrdinalIgnoreCase);
                if (!isEa || launchers.Contains(u.Name, StringComparer.OrdinalIgnoreCase)) continue;
                var dir = u.Location;
                if (dir == null || !Directory.Exists(dir)) continue;

                var g = new Game { Id = "ea:" + u.Key, Name = u.Name, Store = "EA", InstallDir = dir };
                var xml = Path.Combine(dir, "__Installer", "installerdata.xml");
                string contentId = null;
                if (File.Exists(xml))
                {
                    var m = Regex.Match(File.ReadAllText(xml), "<contentID>([^<]+)</contentID>", RegexOptions.IgnoreCase);
                    if (m.Success) contentId = m.Groups[1].Value.Trim();
                }
                if (contentId != null)
                    g.Launch = $"origin2://game/launch?offerIds={Uri.EscapeDataString(contentId)}&autoDownload=1";
                else
                {
                    g.Launch = MainExe(dir, u.Icon);
                    g.WorkDir = g.Launch != null ? Path.GetDirectoryName(g.Launch) : null;
                }
                if (g.Launch != null) yield return g;
            }
        }

        // ---------------- Battle.net ----------------
        static readonly Dictionary<string, string> BnetCodes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["prometheus"] = "Pro", ["fenris"] = "Fen", ["wow"] = "WoW", ["hs_beta"] = "WTCG", ["s2"] = "S2",
            ["s1"] = "S1", ["heroes"] = "Hero", ["diablo3"] = "D3", ["w3"] = "W3", ["osi"] = "OSI",
            ["viper"] = "VIPR", ["odin"] = "ODIN", ["zeus"] = "ZEUS", ["fore"] = "FORE", ["auks"] = "AUKS",
            ["anbs"] = "ANBS", ["rtro"] = "RTRO", ["wlby"] = "WLBY", ["lazarus"] = "LAZR"
        };

        static IEnumerable<Game> BattleNet()
        {
            foreach (var u in UninstallEntries())
            {
                var un = u.Uninstall ?? "";
                if (!un.Contains("Battle.net", StringComparison.OrdinalIgnoreCase) &&
                    !un.Contains("Blizzard Uninstaller", StringComparison.OrdinalIgnoreCase)) continue;
                if (u.Name.Equals("Battle.net", StringComparison.OrdinalIgnoreCase)) continue;
                var dir = u.Location;
                if (dir == null || !Directory.Exists(dir)) continue;

                var g = new Game { Id = "bnet:" + u.Key, Name = u.Name, Store = "Battle.net", InstallDir = dir };
                var uid = Regex.Match(un, "--uid=([A-Za-z0-9_]+)");
                if (uid.Success && BnetCodes.TryGetValue(uid.Groups[1].Value, out var code))
                    g.Launch = "battlenet://" + code;
                else
                {
                    g.Launch = MainExe(dir, u.Icon);
                    g.WorkDir = g.Launch != null ? Path.GetDirectoryName(g.Launch) : null;
                }
                if (g.Launch != null) yield return g;
            }
        }

        // ---------------- Xbox / Game Pass ----------------
        // Installed app packages that contain MicrosoftGame.config are games; the Start menu gives name + AUMID
        // Xbox / Microsoft Store games: the app packages registered for this user (Windows' own list in the
        // registry) whose folder holds a MicrosoftGame.config. No PowerShell: registry reads and one small XML per game.
        static IEnumerable<Game> Xbox()
        {
            const string repo = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
            var found = new Dictionary<string, Game>(StringComparer.OrdinalIgnoreCase);
            using var root = Registry.CurrentUser.OpenSubKey(repo);
            if (root == null) return found.Values;
            foreach (var full in root.GetSubKeyNames())
            {
                try
                {
                    using var k = root.OpenSubKey(full);
                    var dir = k?.GetValue("PackageRootFolder") as string;
                    if (string.IsNullOrEmpty(dir) || !File.Exists(Path.Combine(dir, "MicrosoftGame.config"))) continue;
                    var parts = full.Split('_');          // Name_Version_Arch_Resource_PublisherId
                    if (parts.Length < 5) continue;
                    string pkg = parts[0], family = pkg + "_" + parts[^1];
                    if (found.ContainsKey(family)) continue;

                    var manifest = System.Xml.Linq.XDocument.Load(Path.Combine(dir, "AppxManifest.xml"));
                    var app = manifest.Descendants().Where(e => e.Name.LocalName == "Application")
                        .FirstOrDefault(e => !string.Equals(Visuals(e)?.Attribute("AppListEntry")?.Value, "none", StringComparison.OrdinalIgnoreCase));
                    var appId = app?.Attribute("Id")?.Value;
                    if (string.IsNullOrEmpty(appId)) continue;

                    var name = ResolveName(full, pkg, Visuals(app)?.Attribute("DisplayName")?.Value)
                               ?? ResolveName(full, pkg, k.GetValue("DisplayName") as string)
                               ?? ResolveName(full, pkg, manifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "DisplayName")?.Value)
                               ?? pkg;
                    found[family] = new Game
                    {
                        Id = "xbox:" + family,
                        Name = name.Trim(),
                        Store = "Xbox",
                        Launch = "shell:AppsFolder\\" + family + "!" + appId,
                        InstallDir = dir
                    };
                }
                catch { /* unreadable package: skip it */ }
            }
            return found.Values;

            static System.Xml.Linq.XElement Visuals(System.Xml.Linq.XElement app) =>
                app?.Descendants().FirstOrDefault(e => e.Name.LocalName == "VisualElements");
        }

        // A package's display name can be a reference to its resource file ("ms-resource:...", "@{...}"): Windows resolves it
        static string ResolveName(string fullName, string pkg, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string[] tries;
            if (value.StartsWith("@{")) tries = new[] { value };
            else if (value.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
            {
                var res = value.Substring("ms-resource:".Length);
                if (res.StartsWith("//")) tries = new[] { $"@{{{fullName}?ms-resource:{res}}}" };
                else if (res.StartsWith("/")) tries = new[] { $"@{{{fullName}?ms-resource://{pkg}{res}}}" };
                else tries = new[] { $"@{{{fullName}?ms-resource://{pkg}/Resources/{res}}}", $"@{{{fullName}?ms-resource://{pkg}/{res}}}" };
            }
            else return value;
            var sb = new StringBuilder(512);
            foreach (var t in tries)
            {
                sb.Clear();
                if (SHLoadIndirectString(t, sb, sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0 && !sb.ToString().StartsWith("ms-resource:")) return sb.ToString();
            }
            return null;
        }

        [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern int SHLoadIndirectString(string source, StringBuilder outBuf, int outBufSize, IntPtr reserved);

        // ---------------- helpers ----------------
        static DateTime InstallTime(Game g)
        {
            try
            {
                if (!string.IsNullOrEmpty(g.InstallDir) && Directory.Exists(g.InstallDir)) return Directory.GetCreationTime(g.InstallDir);
                if (!string.IsNullOrEmpty(g.Launch) && File.Exists(g.Launch)) return File.GetCreationTime(g.Launch);
            }
            catch { }
            return DateTime.MinValue;
        }

        static string RegStr(RegistryKey hive, string path, string name)
        {
            try { using var k = hive.OpenSubKey(path); return k?.GetValue(name) as string; } catch { return null; }
        }

        public class UninstallEntry { public string Key, Name, Location, Uninstall, Publisher, Icon; }

        static List<UninstallEntry> _uninstallCache;
        static List<UninstallEntry> UninstallEntries()
        {
            if (_uninstallCache != null) return _uninstallCache;
            var list = new List<UninstallEntry>();
            const string p = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
            var sources = new List<RegistryKey>();
            try { sources.Add(RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(p)); } catch { }
            try { sources.Add(RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32).OpenSubKey(p)); } catch { }
            try { sources.Add(Registry.CurrentUser.OpenSubKey(p)); } catch { }
            foreach (var root in sources.Where(s => s != null))
            {
                using (root)
                    foreach (var sub in root.GetSubKeyNames())
                    {
                        using var k = root.OpenSubKey(sub);
                        var name = k?.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        var icon = (k.GetValue("DisplayIcon") as string)?.Split(',')[0].Trim('"');
                        var loc = (k.GetValue("InstallLocation") as string)?.Trim('"');
                        if (string.IsNullOrWhiteSpace(loc) && icon != null && icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            loc = Path.GetDirectoryName(icon);
                        list.Add(new UninstallEntry
                        {
                            Key = sub, Name = name.Trim(), Location = loc, Icon = icon,
                            Uninstall = k.GetValue("UninstallString") as string,
                            Publisher = k.GetValue("Publisher") as string
                        });
                    }
            }
            _uninstallCache = list.GroupBy(x => x.Key).Select(x => x.First()).ToList();
            return _uninstallCache;
        }

        public static void ResetCache() => _uninstallCache = null;

        // Best guess for the game's executable: the registry icon, else the biggest exe in the folder
        static string MainExe(string dir, string icon)
        {
            if (icon != null && icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(icon) &&
                !Path.GetFileName(icon).Contains("unins", StringComparison.OrdinalIgnoreCase))
                return icon;
            var bad = new[] { "unins", "crash", "setup", "redist", "vc_", "dxsetup", "installer", "helper", "report", "cleanup", "touchup" };
            try
            {
                return Directory.EnumerateFiles(dir, "*.exe", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true })
                    .Where(f => !bad.Any(b => Path.GetFileName(f).Contains(b, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(f => new FileInfo(f).Length)
                    .FirstOrDefault();
            }
            catch { return null; }
        }

    }
}
