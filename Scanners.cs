using System;
using System.Collections.Generic;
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
        // Stores that couldn't be read in the last scan: the library keeps the games it had for them
        public static readonly HashSet<string> Failed = new HashSet<string>();

        public static List<Game> ScanAll()
        {
            Failed.Clear();
            var all = new List<Game>();
            void Run(string name, Func<IEnumerable<Game>> f)
            {
                try
                {
                    var list = f().ToList();
                    all.AddRange(list);
                    Log.W($"{name}: {list.Count} games");
                }
                catch (Exception ex) { Failed.Add(name); Log.W($"{name}: {ex}"); }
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
                foreach (Match m in Regex.Matches(ReadShared(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    libs.Add(m.Groups[1].Value.Replace("\\\\", "\\"));

            var skipIds = new HashSet<string> { "228980", "1070560", "1391110", "1628350", "1493710", "2180100" }; // redistributables / runtimes
            foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var apps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(apps)) continue;
                foreach (var acf in Directory.GetFiles(apps, "appmanifest_*.acf"))
                {
                    string text;
                    try { text = ReadShared(acf); } catch { continue; }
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
                try
                {
                    using var text = OpenShared(file);
                    ReadLastPlayed(text, result);
                }
                catch { /* unreadable now: read again at the next change */ }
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

        // Minimal reader for Steam's text format ("key" "value" / "key" { ... }); keeps the newest date per game.
        // Steam rewrites this file (up to some MB) again and again while it runs: it is read in small pieces and only
        // the few texts looked for are compared, so nothing piles up in memory.
        static void ReadLastPlayed(TextReader reader, Dictionary<string, DateTime> into)
        {
            const long MaxUnix = 253402300799;               // year 9999: beyond it, it isn't a date
            var buf = new char[8192];
            Span<char> text = stackalloc char[64], key = stackalloc char[64];   // longer texts are cut: none of those looked for is
            int textLen = 0, keyLen = -1;                    // keyLen -1: the next text is a key
            int depth = 0;                                   // open blocks: UserLocalConfigStore > Software > Valve > Steam > apps > <appid>
            bool steam = false, apps = false;
            string app = null;
            bool inText = false, escaped = false, slash = false, comment = false;
            int n;
            while ((n = reader.Read(buf, 0, buf.Length)) > 0)
                for (int i = 0; i < n; i++)
                {
                    char c = buf[i];
                    if (inText)
                    {
                        if (escaped || c != '"')
                        {
                            escaped = !escaped && c == '\\';
                            if (textLen < text.Length) text[textLen] = c;
                            textLen++;
                            continue;
                        }
                        inText = false;
                        if (keyLen < 0) { text.CopyTo(key); keyLen = textLen; continue; }
                        if (depth == 6 && apps && Is(key, keyLen, "LastPlayed") && textLen <= text.Length
                            && long.TryParse(text[..textLen], out long unix) && unix > 0 && unix <= MaxUnix)
                        {
                            var when = DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime;
                            if (!into.TryGetValue(app, out var old) || when > old) into[app] = when;
                        }
                        keyLen = -1;
                        continue;
                    }
                    if (comment) { comment = c != '\n'; continue; }
                    if (c == '/') { comment = slash; slash = !slash; continue; }
                    slash = false;
                    if (c == '"') { inText = true; textLen = 0; }
                    else if (c == '{')
                    {
                        if (depth == 3) steam = Is(key, keyLen, "Steam");
                        else if (depth == 4) apps = steam && Is(key, keyLen, "apps");
                        else if (depth == 5 && apps) app = new string(key[..Math.Clamp(keyLen, 0, key.Length)]);
                        depth++;
                        keyLen = -1;
                    }
                    else if (c == '}') { if (depth > 0) depth--; keyLen = -1; }
                }

            static bool Is(ReadOnlySpan<char> text, int length, string what) =>
                length == what.Length && text[..length].Equals(what, StringComparison.OrdinalIgnoreCase);
        }

        // Files a store may be writing at the same moment: read without getting in its way
        static StreamReader OpenShared(string path) =>
            new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

        static string ReadShared(string path)
        {
            using var r = OpenShared(path);
            return r.ReadToEnd();
        }

        static string AcfVal(string text, string key)
        {
            // quotes and backslashes inside the value are written \" and \\
            var m = Regex.Match(text, "\"" + key + "\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.IgnoreCase);
            return m.Success ? Regex.Replace(m.Groups[1].Value, @"\\([\\""])", "$1") : null;
        }

        // The official vertical cover Steam keeps on this PC for a game (null if not there)
        public static string SteamOfficialCover(string appId)
        {
            if (string.IsNullOrEmpty(appId)) return null;
            var root = SteamRoot();
            return string.IsNullOrEmpty(root) ? null : SteamLocalCover(root, appId);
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
        // Two launchers, and a PC can have either: the current one (installed per user) lists its games in installations.jsonl,
        // the previous one has a .item file per game in its Manifests folder. The registry says where each keeps its data,
        // and those records say where each game is, on any drive.
        static IEnumerable<Game> Epic()
        {
            const string key = @"SOFTWARE\Epic Games\EpicGamesLauncher", key32 = @"SOFTWARE\WOW6432Node\Epic Games\EpicGamesLauncher";
            var folders = new[]
                {
                    RegStr(Registry.CurrentUser, key, "AppDataPath"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "com.epicgames.eglv2"),
                    RegStr(Registry.LocalMachine, key32, "AppDataPath"),
                    RegStr(Registry.LocalMachine, key, "AppDataPath"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data")
                }
                .Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Replace('/', '\\').TrimEnd('\\'))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var seen = new HashSet<string>();
            foreach (var g in folders.SelectMany(EpicInstalls).Concat(folders.SelectMany(EpicManifests)))
                if (seen.Add(g.Id)) yield return g;
        }

        // The current launcher
        static IEnumerable<Game> EpicInstalls(string data)
        {
            var journal = Path.Combine(data, "installations.jsonl");
            var installs = EpicJournal(journal) ?? EpicJournal(journal + ".prev");
            if (installs == null) yield break;
            Dictionary<string, EpicInfo> catalog = null;
            foreach (var (id, r) in installs)
            {
                var app = JStr(r, "artifactId"); var dir = JStr(r, "dir")?.Replace('/', '\\'); var ns = JStr(r, "namespace");
                var item = JStr(r, "itemId") ?? ""; var exe = JStr(r, "launchExecutable");
                if (JIs(r, "deleted", JsonValueKind.True) || string.IsNullOrEmpty(app) || string.IsNullOrEmpty(dir)) continue;
                if (ns == "ue" || JIs(r, "isFab", JsonValueKind.True)) continue;                                       // Unreal Engine and its plugins
                if (JIs(r, "complete", JsonValueKind.False) && string.IsNullOrEmpty(JStr(r, "version"))) continue;     // first download not finished
                if (!Directory.Exists(dir)) continue;

                // The .item file of a game that came from the previous launcher is kept; for the others there is the catalog
                var info = EpicKept(data, id);
                if (info?.Name == null || info.Categories == null)
                {
                    catalog ??= EpicCatalog(data, installs.Values.Select(x => JStr(x, "itemId")).Where(x => x != null).ToHashSet());
                    if (catalog.TryGetValue(item, out var c))
                        info = info == null ? c : new EpicInfo { Name = info.Name ?? c.Name, Categories = info.Categories ?? c.Categories, PartOfAnother = info.PartOfAnother };
                }
                info ??= new EpicInfo();
                if (!string.IsNullOrEmpty(JStr(r, "parentInstallationId"))) info.PartOfAnother = true;
                if (!EpicIsGame(info, exe)) continue;
                yield return EpicGame(app, info.Name ?? EpicFolderName(dir), ns, item, dir);
            }
        }

        // The previous launcher
        static IEnumerable<Game> EpicManifests(string data)
        {
            var dir = Path.Combine(data, "Manifests");
            if (!Directory.Exists(dir)) yield break;
            foreach (var file in Directory.GetFiles(dir, "*.item"))
            {
                Game g = null;
                try
                {
                    using var doc = JsonDocument.Parse(ReadShared(file));
                    var r = doc.RootElement;
                    var app = JStr(r, "AppName"); var loc = JStr(r, "InstallLocation"); var info = EpicItem(r);
                    if (app == null || loc == null || !EpicIsGame(info, JStr(r, "LaunchExecutable")) || !Directory.Exists(loc)) continue;
                    g = EpicGame(app, info.Name ?? app, JStr(r, "CatalogNamespace"), JStr(r, "CatalogItemId"), loc);
                }
                catch { }
                if (g != null) yield return g;
            }
        }

        static Game EpicGame(string app, string name, string ns, string item, string dir)
        {
            var id = string.IsNullOrEmpty(ns) || string.IsNullOrEmpty(item) ? Uri.EscapeDataString(app)
                     : $"{Uri.EscapeDataString(ns)}%3A{Uri.EscapeDataString(item)}%3A{Uri.EscapeDataString(app)}";
            return new Game { Id = "epic:" + app, Name = name, Store = "Epic", Launch = $"com.epicgames.launcher://apps/{id}?action=launch&silent=true", InstallDir = dir };
        }

        class EpicInfo { public string Name; public List<string> Categories; public bool PartOfAnother; }

        // DLC and tools are listed like the games. Belonging to another item isn't enough to be a DLC: Fortnite belongs to
        // its own editor. A DLC has no program to start.
        static bool EpicIsGame(EpicInfo i, string exe)
        {
            if (i.Categories == null) return !i.PartOfAnother;
            if (!i.Categories.Contains("games") || i.Categories.Contains("addons") || i.Categories.Contains("plugins")) return false;
            return !i.PartOfAnother || !string.IsNullOrEmpty(exe);
        }

        static EpicInfo EpicItem(JsonElement r)
        {
            var main = JStr(r, "MainGameAppName"); var name = JStr(r, "DisplayName");
            return new EpicInfo
            {
                Name = string.IsNullOrWhiteSpace(name) ? null : name,
                Categories = r.TryGetProperty("AppCategories", out var c) && c.ValueKind == JsonValueKind.Array ? c.EnumerateArray().Select(x => x.GetString()).ToList() : null,
                PartOfAnother = !string.IsNullOrEmpty(main) && main != JStr(r, "AppName")
            };
        }

        static EpicInfo EpicKept(string data, string installId)
        {
            try
            {
                var file = Path.Combine(data, "import-scan", "v1-items", installId + ".item");
                if (!File.Exists(file)) return null;
                using var doc = JsonDocument.Parse(ReadShared(file));
                return EpicItem(doc.RootElement);
            }
            catch { return null; }
        }

        // One line per change of an install: the last one says how it is now. Null if the file isn't there or can't be understood
        static Dictionary<string, JsonElement> EpicJournal(string file)
        {
            if (!File.Exists(file)) return null;
            var last = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            bool any = false;
            using var reader = OpenShared(file);
            while (reader.ReadLine() is string line)
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    any = true;
                    var id = JStr(doc.RootElement, "installationId");
                    if (!string.IsNullOrEmpty(id)) last[id] = doc.RootElement.Clone();       // no id: the header
                }
                catch (JsonException) { /* a line the launcher is still writing */ }
            return any ? last : null;
        }

        // Titles and categories from what the launcher keeps of the catalog, then of the library of the account
        static Dictionary<string, EpicInfo> EpicCatalog(string data, HashSet<string> wanted)
        {
            var found = new Dictionary<string, EpicInfo>();
            var cache = Path.Combine(data, "cache", "prod");
            void Read(string file, Action<JsonElement> items)
            {
                try
                {
                    if (!File.Exists(file)) return;
                    using var s = OpenShared(file);
                    using var doc = JsonDocument.Parse(s.BaseStream);
                    if (doc.RootElement.TryGetProperty("items", out var i)) items(i);
                }
                catch { /* the launcher rewrites these files: without them the folder gives the name */ }
            }
            Read(Path.Combine(cache, "catalog-cache.json"), items =>
            {
                foreach (var e in items.EnumerateObject())
                {
                    if (!wanted.Contains(e.Name) || !e.Value.TryGetProperty("item", out var it)) continue;
                    var title = JStr(it, "title"); List<string> cats = null;
                    if (it.TryGetProperty("categories", out var c) && c.ValueKind == JsonValueKind.Array && c.GetArrayLength() > 0) cats = c.EnumerateArray().Select(x => JStr(x, "path")).ToList();
                    found[e.Name] = new EpicInfo { Name = string.IsNullOrWhiteSpace(title) ? null : title.Trim(), Categories = cats, PartOfAnother = JIs(it, "mainGameItem", JsonValueKind.Object) };
                }
            });
            if (wanted.All(w => found.TryGetValue(w, out var f) && f.Name != null)) return found;
            try
            {
                var accounts = Path.Combine(cache, "account");
                if (Directory.Exists(accounts))
                    foreach (var dir in Directory.GetDirectories(accounts))
                        Read(Path.Combine(dir, "library-cache.json"), items =>
                        {
                            foreach (var e in items.EnumerateArray())
                            {
                                var title = JStr(e, "title"); var id = e.TryGetProperty("appId", out var a) ? JStr(a, "itemId") : null;
                                if (string.IsNullOrWhiteSpace(title) || id == null || !wanted.Contains(id)) continue;
                                if (!found.TryGetValue(id, out var f)) found[id] = f = new EpicInfo();
                                f.Name ??= title.Trim();
                            }
                        });
            }
            catch { }
            return found;
        }

        // "TheEscapists2" -> "The Escapists 2", when nothing else has the title
        static string EpicFolderName(string dir)
        {
            var name = Path.GetFileName(dir.TrimEnd('\\'));
            return name.Contains(' ') ? name : Regex.Replace(name, @"(?<=\p{Ll})(?=[\p{Lu}\d])|(?<=\d)(?=\p{Lu})", " ");
        }

        static string JStr(JsonElement e, string key) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        static bool JIs(JsonElement e, string key, JsonValueKind kind) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == kind;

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
                    var m = Regex.Match(ReadShared(xml), "<contentID>([^<]+)</contentID>", RegexOptions.IgnoreCase);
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

        class UninstallEntry { public string Key, Name, Location, Uninstall, Publisher, Icon; }

        static List<UninstallEntry> _uninstallCache;
        static List<UninstallEntry> UninstallEntries()
        {
            if (_uninstallCache != null) return _uninstallCache;
            var list = new List<UninstallEntry>();
            WindowsFacts.Keys(WindowsFacts.Uninstall, (key, k) =>
            {
                var name = k.GetValue("DisplayName") as string;
                if (string.IsNullOrWhiteSpace(name)) return;
                var icon = (k.GetValue("DisplayIcon") as string)?.Split(',')[0].Trim('"');
                var loc = (k.GetValue("InstallLocation") as string)?.Trim('"');
                if (string.IsNullOrWhiteSpace(loc) && icon != null && icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    loc = Path.GetDirectoryName(icon);
                list.Add(new UninstallEntry
                {
                    Key = key, Name = name.Trim(), Location = loc, Icon = icon,
                    Uninstall = k.GetValue("UninstallString") as string,
                    Publisher = k.GetValue("Publisher") as string
                });
            });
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
