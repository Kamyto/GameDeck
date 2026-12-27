using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace GameDeck
{
    // Decides which apps the "Installed apps" page offers. No list of names: everything comes from what Windows knows
    // about the programs of this PC (see WindowsFacts), so it works the same on any PC and in any language.
    // The normal list is meant to be short: installed programs with a clear main window app, and portable ones in use.
    // Whatever is in doubt is only in "Show all".
    public static class AppPicker
    {
        public sealed record Program(string Name, string Version, string Location, string Icon, string Uninstaller, bool PartOfWindows);
        public sealed record Entry(string Name, string Id, string Target);                                   // of the Start menu
        public sealed record ExeInfo(bool Window, bool Packed, string Product, string Description);          // Window: not a console tool; Packed: mostly data (like a setup)
        public sealed record Pick(string Name, string Id, string Target, bool Main);                         // Main: in the normal list

        public sealed class Facts
        {
            public List<Program> Programs = new();
            public List<Entry> Entries = new();
            public HashSet<string> AppPaths = new(NoCase), Shortcuts = new(NoCase);        // registered as main program; with an icon on the desktop
            public Dictionary<string, int> Used = new(NoCase);                              // how many times each program was opened
            public List<string> StoreLaunchers = new();
            public HashSet<string> WindowsProducts = new(NoCase), SharedFolders = new(NoCase);
            public string WindowsFolder, Self;
            public Func<string, ExeInfo> Info;                                              // null: not a program, or not there
        }

        static readonly StringComparer NoCase = StringComparer.OrdinalIgnoreCase;
        static readonly Regex Packaged = new(@"^[\w.\-]+_[a-z0-9]{13}!", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static List<Pick> Choose(Facts f)
        {
            var picks = new Dictionary<string, Pick>(NoCase);
            void Add(Pick p) { if (!picks.TryGetValue(p.Target ?? p.Id, out var old) || (p.Main && !old.Main)) picks[p.Target ?? p.Id] = p; }

            var uninstallers = f.Programs.Select(p => p.Uninstaller).Where(u => u != null).ToHashSet(NoCase);
            var desktop = f.Entries.Where(e => !Packaged.IsMatch(e.Id) && !IsAddress(e.Id) && (e.Target == null || IsExe(e.Target))).ToList();
            var places = f.Programs.Where(p => IsOwnFolder(f, p.Location)).OrderByDescending(p => p.Location.Length).ToList();
            var byPlace = desktop.Where(e => e.Target != null).ToLookup(e => places.FirstOrDefault(p => IsInside(e.Target, p.Location)));

            // 1. installed programs
            var titles = new HashSet<string>(NoCase);
            foreach (var p in f.Programs)
            {
                titles.Add(Plain(p.Name, p.Version));
                bool allowed = !p.PartOfWindows && !f.StoreLaunchers.Any(l => IsOwnFolder(f, p.Location) && IsInside(l, p.Location));
                foreach (var m in MainOf(f, p, byPlace[p].ToList(), desktop))
                    Add(m with { Main = m.Main && allowed && !IsWindows(f, m.Target) && !f.StoreLaunchers.Contains(m.Target ?? "", NoCase) });
            }

            // 2. portable programs: opened more than once and not in the folder of an installed one. A setup is mostly the data
            //    it carries and isn't opened again and again, and often has the name of the program it installed
            var portable = f.Used.Where(u => u.Value >= 2 && IsExe(u.Key) && !uninstallers.Contains(u.Key) && !IsWindows(f, u.Key)
                                             && !places.Any(p => IsInside(u.Key, p.Location)) && !f.StoreLaunchers.Any(l => IsInside(u.Key, FolderOf(l)))
                                             && !NoCase.Equals(FileOf(u.Key), FileOf(f.Self)))
                                 .Select(u => (Path: u.Key, Count: u.Value, Info: f.Info(u.Key)))
                                 .Where(u => u.Info is { Window: true } && (!u.Info.Packed || u.Count >= 5))
                                 .Select(u => (u.Path, u.Count, Name: First(u.Info.Product, u.Info.Description, FileOf(u.Path)[..^4])))
                                 .Where(u => !titles.Contains(Plain(u.Name, null)));
            foreach (var same in portable.GroupBy(u => u.Name + "|" + FileOf(u.Path), NoCase))      // copies of the same one: the most used
            {
                var u = same.OrderByDescending(x => x.Count).First();
                Add(new Pick(Title(u.Name, null), u.Path, u.Path, true));
            }

            // 3. the rest, for "Show all": Microsoft Store and Windows apps, and what is in the Start menu but isn't installed
            var listed = f.Programs.Where(p => IsOwnFolder(f, p.Location) && picks.Values.Any(k => k.Target != null && IsInside(k.Target, p.Location))).ToList();
            var setup = f.WindowsFolder.TrimEnd('\\') + @"\System32\msiexec.exe";                      // only used there to uninstall
            foreach (var e in f.Entries)
            {
                if (IsAddress(e.Id) || (e.Target != null && (!IsExe(e.Target) || uninstallers.Contains(e.Target) || NoCase.Equals(e.Target, setup)))) continue;
                if (e.Target != null && listed.Any(p => IsInside(e.Target, p.Location))) continue;
                if (picks.Values.Any(k => NoCase.Equals(k.Id, e.Id))) continue;
                Add(new Pick(e.Name, e.Id, e.Target, false));
            }
            return picks.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        // What starts an installed program. Usually one app; a suite (Office) has several of its own
        static IEnumerable<Pick> MainOf(Facts f, Program p, List<Entry> inside, List<Entry> all)
        {
            var title = Plain(p.Name, p.Version);
            bool Window(string path) => path == null || IsInside(path, f.WindowsFolder.TrimEnd('\\') + @"\Installer") || f.Info(path) is { Window: true };

            // the entry with its very name. (Started through it, not by its file: it can have arguments, and it survives updates)
            var named = inside.Concat(all).FirstOrDefault(e => Plain(e.Name, p.Version) == title);
            if (named != null) return One(new Pick(named.Name, named.Id, named.Target, Window(named.Target)));

            var entries = inside.Where(e => !NoCase.Equals(e.Target, p.Uninstaller) && f.Info(e.Target) != null).ToList();

            // the program its icon in the list of the installed ones comes from
            if (p.Icon != null && IsExe(p.Icon) && !NoCase.Equals(p.Icon, p.Uninstaller) && !IsInside(p.Icon, f.WindowsFolder) && f.Info(p.Icon) is { } icon)
            {
                var e = entries.Where(x => NoCase.Equals(x.Target, p.Icon)).OrderBy(x => x.Name.Length).FirstOrDefault();
                // a component that only other programs use (a runtime) has no entry, no icon and was never opened
                bool forUser = e != null || entries.Count > 0 || f.AppPaths.Contains(p.Icon) || f.Shortcuts.Contains(p.Icon) || f.Used.ContainsKey(p.Icon);
                return One(new Pick(Title(p.Name, p.Version), e?.Id ?? p.Icon, p.Icon, icon.Window && forUser));
            }

            // the apps it registered as main programs: Word and Excel, not the tools of Office
            var main = entries.Where(e => f.AppPaths.Contains(e.Target)).GroupBy(e => e.Target, NoCase).Select(g => g.OrderBy(e => e.Name.Length).First()).ToList();
            if (main.Count > 0) return main.Select(e => new Pick(e.Name, e.Id, e.Target, Window(e.Target)));

            int Uses(string path) => f.Used.TryGetValue(path, out int n) ? n : 0;
            if (entries.Count > 0)      // several tools and none is the main one: in doubt
            {
                var e = entries.OrderByDescending(x => Uses(x.Target)).ThenBy(x => x.Name.Length).First();
                return One(new Pick(Title(p.Name, p.Version), e.Id, e.Target, false));
            }

            // nothing in the Start menu
            if (!IsOwnFolder(f, p.Location)) return Array.Empty<Pick>();
            var exe = f.Used.Keys.Concat(f.Shortcuts).Concat(f.AppPaths).Distinct(NoCase)
                       .Where(x => IsExe(x) && IsInside(x, p.Location) && !NoCase.Equals(x, p.Uninstaller) && f.Info(x) is { Window: true })
                       .OrderByDescending(Uses).FirstOrDefault();
            return exe == null ? Array.Empty<Pick>() : One(new Pick(Title(p.Name, p.Version), exe, exe, true));
        }

        static Pick[] One(Pick p) => new[] { p };

        // Part of Windows: it is in its folder, or its file says so
        static bool IsWindows(Facts f, string path)
        {
            if (path == null) return false;
            // (the shortcuts of some setups point to an icon kept in Windows\Installer: those are programs)
            if (IsInside(path, f.WindowsFolder)) return !IsInside(path, f.WindowsFolder.TrimEnd('\\') + @"\Installer");
            return f.Info(path)?.Product is { Length: > 0 } product && f.WindowsProducts.Contains(product);
        }

        // "7-Zip 24.08 (x64)" -> "7-Zip"
        static string Title(string name, string version)
        {
            var s = Regex.Replace(name, @"\s*[\(\[][^\)\]]*[\)\]]", " ");
            if (!string.IsNullOrWhiteSpace(version)) s = s.Replace(version, " ", StringComparison.OrdinalIgnoreCase);
            s = Regex.Replace(s, @"\s+v?\d+(\.\d+)+\S*", " ", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\s+", " ").Trim(' ', '-', ',');
            return s.Length > 1 ? s : name.Trim();
        }

        static string Plain(string name, string version) => Title(name, version).ToLowerInvariant();

        // Not a whole drive, "Program Files" and the like: anything could be in there
        static bool IsOwnFolder(Facts f, string dir) => dir?.TrimEnd('\\').Length > 2 && !f.SharedFolders.Contains(dir.TrimEnd('\\'));

        static string First(params string[] texts) => texts.First(t => !string.IsNullOrWhiteSpace(t)).Trim();
        static bool IsAddress(string id) => id.Contains("://") || id.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
        static bool IsExe(string path) => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        static bool IsInside(string path, string dir) => path.StartsWith(dir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        static string FileOf(string path) => path[(path.LastIndexOf('\\') + 1)..];
        static string FolderOf(string path) => path[..Math.Max(0, path.LastIndexOf('\\'))];
    }
}
