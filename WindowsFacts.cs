using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace GameDeck
{
    // What Windows itself knows about the programs of this PC, for AppPicker
    public static class WindowsFacts
    {
        static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        public static AppPicker.Facts Read(List<AppPicker.Entry> startMenu, IEnumerable<string> desktopTargets)
        {
            var files = new Dictionary<string, AppPicker.ExeInfo>(StringComparer.OrdinalIgnoreCase);
            var f = new AppPicker.Facts
            {
                Entries = startMenu, Programs = Programs(), Used = Used(), StoreLaunchers = StoreLaunchers(),
                WindowsFolder = Windows, Self = Environment.ProcessPath ?? "",
                Info = path =>
                {
                    if (!files.TryGetValue(path, out var info)) files[path] = info = ReadExe(path);
                    return info;
                }
            };
            foreach (var p in AppPaths()) f.AppPaths.Add(p);
            foreach (var t in desktopTargets) f.Shortcuts.Add(t);
            // the product its own files belong to, in the language of this Windows
            foreach (var file in new[] { @"explorer.exe", @"regedit.exe", @"System32\cmd.exe", @"System32\svchost.exe" })
                if (f.Info(Path.Combine(Windows, file))?.Product is { Length: > 0 } product) f.WindowsProducts.Add(product);
            foreach (Environment.SpecialFolder s in Enum.GetValues(typeof(Environment.SpecialFolder)))
                AddShared(Environment.GetFolderPath(s));
            AddShared(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"));
            AddShared(Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
            AddShared(KnownFolder(new Guid("374de290-123f-4565-9164-39c4925e467b")));   // Downloads
            return f;

            void AddShared(string dir) { if (!string.IsNullOrEmpty(dir)) f.SharedFolders.Add(dir.TrimEnd('\\')); }
        }

        // ---------------- installed programs: the list of Settings > Apps, and of uninstallers ----------------

        static List<AppPicker.Program> Programs()
        {
            var list = new List<AppPicker.Program>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Keys(Uninstall, (key, k) =>
                {
                    var name = (k.GetValue("DisplayName") as string)?.Trim();
                    // hidden components and updates, which that list doesn't show either
                    if (string.IsNullOrEmpty(name) || Is(k, "SystemComponent") || k.GetValue("ParentKeyName") != null || k.GetValue("ReleaseType") != null) return;
                    if (!seen.Add(key + "|" + name)) return;
                    var uninstaller = ExeOf(k.GetValue("UninstallString") as string);
                    var icon = Rooted((k.GetValue("DisplayIcon") as string)?.Split(',')[0]);
                    // it can't be removed, or its setup is kept by Windows too: it came with Windows
                    bool partOfWindows = Is(k, "NoRemove") || (uninstaller != null && !IsInWindows(uninstaller) &&
                        new[] { "System32", "SysWOW64" }.Any(d => File.Exists(Path.Combine(Windows, d, Path.GetFileName(uninstaller)))));
                    list.Add(new AppPicker.Program(name, k.GetValue("DisplayVersion") as string, LocationOf(k, icon, uninstaller), icon, uninstaller, partOfWindows));
                });
            return list;
        }

        static string LocationOf(RegistryKey k, string icon, string uninstaller)
        {
            var dir = Rooted(k.GetValue("InstallLocation") as string);
            if (dir != null && Directory.Exists(dir)) return dir;
            var near = new[] { icon, uninstaller }.Where(p => p != null && !IsInWindows(p)).Select(Path.GetDirectoryName).Where(d => !string.IsNullOrEmpty(d)).OrderBy(d => d.Length).ToList();
            return near.FirstOrDefault();
        }

        // ---------------- other places where programs are registered ----------------

        // The main programs, those that can be started by name with Win+R
        static IEnumerable<string> AppPaths()
        {
            var found = new List<string>();
            Keys(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", (_, k) => { if (Rooted(k.GetValue(null) as string) is { } p) found.Add(p); });
            return found;
        }

        // The programs opened from Explorer, with how many times (the names are written with the letters shifted by 13)
        static Dictionary<string, int> Used()
        {
            var used = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist\{CEBFF5CD-ACE2-4F4F-9178-9926F41749EA}\Count");
                foreach (var coded in k?.GetValueNames() ?? Array.Empty<string>())
                {
                    if (k.GetValue(coded) is not byte[] { Length: >= 8 } data) continue;
                    var path = string.Concat(coded.Select(c => c is >= 'a' and <= 'z' ? (char)('a' + (c - 'a' + 13) % 26) : c is >= 'A' and <= 'Z' ? (char)('A' + (c - 'A' + 13) % 26) : c));
                    if (path.StartsWith('{') && path.IndexOf('}') is var end and > 0 && Guid.TryParse(path[..(end + 1)], out var folder))
                        path = KnownFolder(folder) + path[(end + 1)..];
                    int count = BitConverter.ToInt32(data, 4);
                    if (count > 0 && Rooted(path) is { } p) used[p] = count;
                }
            }
            catch { /* not kept on this PC */ }
            return used;
        }

        // The programs that start the games of the stores: those that open their addresses
        static List<string> StoreLaunchers()
        {
            var found = new List<string>();
            foreach (var scheme in new[] { "steam", "com.epicgames.launcher", "goggalaxy", "uplay", "origin2", "battlenet" })
                try
                {
                    using var k = Registry.ClassesRoot.OpenSubKey(scheme + @"\shell\open\command");
                    if (ExeOf(k?.GetValue(null) as string) is { } exe) found.Add(exe);
                }
                catch { }
            return found;
        }

        // ---------------- program files ----------------

        static AppPicker.ExeInfo ReadExe(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                bool window, packed;
                using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var b = new byte[4096];
                    int n = s.ReadAtLeast(b, b.Length, throwOnEndOfStream: false);
                    int pe = BitConverter.ToInt32(b, 0x3C);
                    if (b[0] != 'M' || b[1] != 'Z' || pe < 0 || pe + 300 > n || b[pe] != 'P' || b[pe + 1] != 'E') return null;
                    int sections = BitConverter.ToUInt16(b, pe + 6), optional = pe + 24, table = optional + BitConverter.ToUInt16(b, pe + 20);
                    window = BitConverter.ToUInt16(b, optional + 68) == 2;          // 2: windows, 3: console
                    int folders = optional + (BitConverter.ToUInt16(b, optional) == 0x20B ? 112 : 96);
                    long code = BitConverter.ToUInt32(b, folders + 4 * 8 + 4);       // the signature is after the program too
                    long end = 0;
                    for (int i = 0; i < sections && table + (i + 1) * 40 <= n; i++)
                        end = Math.Max(end, (long)BitConverter.ToUInt32(b, table + i * 40 + 20) + BitConverter.ToUInt32(b, table + i * 40 + 16));
                    packed = s.Length - end - code > s.Length / 2;
                }
                var v = FileVersionInfo.GetVersionInfo(path);
                return new AppPicker.ExeInfo(window, packed, v.ProductName?.Trim(), v.FileDescription?.Trim());
            }
            catch { return null; }
        }

        // ---------------- helpers ----------------

        public const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

        // Every key under a path: those for everyone (of 64 and 32 bit programs), then those of this user
        public static void Keys(string path, Action<string, RegistryKey> each)
        {
            foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Default) })
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var list = root.OpenSubKey(path);
                    foreach (var name in list?.GetSubKeyNames() ?? Array.Empty<string>())
                        try
                        {
                            using var k = list.OpenSubKey(name);
                            if (k != null) each(name, k);
                        }
                        catch { /* unreadable entry */ }
                }
                catch { }
        }

        static bool Is(RegistryKey k, string value) => k.GetValue(value) is int n && n != 0;
        static bool IsInWindows(string path) => path.StartsWith(Windows.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

        static string Rooted(string path)
        {
            path = Environment.ExpandEnvironmentVariables(path ?? "").Trim().Trim('"').Replace('/', '\\');
            return path.Length > 3 && path[1] == ':' && path[2] == '\\' ? path : null;
        }

        // "C:\App\unins000.exe" /SILENT -> C:\App\unins000.exe
        static string ExeOf(string command)
        {
            command = command?.Trim() ?? "";
            if (command.StartsWith('"')) return Rooted(command.Split('"')[1]);
            int i = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            return i < 0 ? null : Rooted(command[..(i + 4)]);
        }

        static string KnownFolder(Guid id)
        {
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out IntPtr p) < 0) return "";
            try { return Marshal.PtrToStringUni(p); }
            finally { Marshal.FreeCoTaskMem(p); }
        }

        [DllImport("shell32.dll")]
        static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
    }
}
