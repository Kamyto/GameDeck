using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameDeck
{
    // A single entry in the library (scanned from a store or added manually)
    public class Game : INotifyPropertyChanged
    {
        public string Id { get; set; }            // "store:key", unique
        public string Name { get; set; }
        public string Store { get; set; }
        public string Launch { get; set; }        // URI (steam://...) or exe path
        public string Args { get; set; }
        public string WorkDir { get; set; }
        public string InstallDir { get; set; }
        public string SteamAppId { get; set; }
        public bool Manual { get; set; }
        public DateTime LastPlayed { get; set; }
        public bool NoCoverFound { get; set; }    // SteamGridDB returned nothing; don't retry every start
        public bool CustomCover { get; set; }     // chosen with "Set cover": kept over scans

        private string _cover;
        public string CoverPath
        {
            get => _cover;
            set
            {
                _cover = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CoverPath)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumb)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Chip)));
            }
        }

        // Frosted disc behind the store logo, made from this cover (ready together with Thumb)
        [JsonIgnore]
        public System.Windows.Media.ImageSource Chip => ThumbCache.TryGetChip(_cover);

        // Small decoded cover for the tile; loaded in background, null until ready
        [JsonIgnore]
        public System.Windows.Media.ImageSource Thumb
        {
            get
            {
                var b = ThumbCache.TryGet(_cover);
                if (b == null) ThumbCache.Request(_cover);
                return b;
            }
        }

        public void RaiseThumbChanged()
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumb)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Chip)));
        }

        public DateTime InstalledAt { get; set; }      // folder creation time (or when added by hand)

        private bool _fav;
        [JsonIgnore]
        public bool IsFavorite
        {
            get => _fav;
            set { _fav = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFavorite))); }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    public class Settings
    {
        // The SteamGridDB key is saved encrypted with the Windows account (DPAPI): the file never holds it in clear,
        // and a copy of the file is useless on another PC or account
        [JsonIgnore] public string SteamGridDbKey { get; set; } = "";

        [JsonPropertyName("SteamGridDbKeyProtected")]
        public string KeyProtected
        {
            get => Dpapi.Protect(SteamGridDbKey);
            set { var k = Dpapi.Unprotect(value); if (!string.IsNullOrEmpty(k)) SteamGridDbKey = k; }
        }

        // older versions saved the key in clear: it is read once and never written again
        [JsonPropertyName("SteamGridDbKey"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string LegacyKey
        {
            get => null;
            set { if (!string.IsNullOrEmpty(value) && string.IsNullOrEmpty(SteamGridDbKey)) SteamGridDbKey = value; }
        }

        public bool ShowHidden { get; set; }
        public string Theme { get; set; } = "System";   // System | Light | Dark
    }

    public class LibraryData
    {
        public Settings Settings { get; set; } = new Settings();
        public List<Game> Games { get; set; } = new List<Game>();
        public HashSet<string> Hidden { get; set; } = new HashSet<string>();
        public HashSet<string> Favorites { get; set; } = new HashSet<string>();
    }

    public static class Storage
    {
        public static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GameDeck");
        public static readonly string CoverDir = Path.Combine(Dir, "covers");
        // A debug copy (debug.flag next to the exe) keeps its own copy of the library next to the exe,
        // so it can run beside the normal app without touching its data (covers are shared)
        static string DataDir => Log.Enabled ? Path.Combine(AppContext.BaseDirectory, "data") : Dir;
        static string FilePath => Path.Combine(DataDir, "library.json");
        static readonly JsonSerializerOptions Opts = new JsonSerializerOptions { WriteIndented = true };

        public static LibraryData Load()
        {
            try
            {
                var real = Path.Combine(Dir, "library.json");
                if (Log.Enabled && !File.Exists(FilePath) && File.Exists(real))
                {
                    Directory.CreateDirectory(DataDir);
                    File.Copy(real, FilePath);
                }
                if (File.Exists(FilePath))
                    return JsonSerializer.Deserialize<LibraryData>(File.ReadAllText(FilePath), Opts) ?? new LibraryData();
            }
            catch { /* corrupted file: start fresh, keep a backup */
                try { File.Copy(FilePath, FilePath + ".bak", true); } catch { }
            }
            return new LibraryData();
        }

        public static void Save(LibraryData data)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(data, Opts));
                File.Move(tmp, FilePath, true);
            }
            catch { }
        }

        // Merge a fresh scan with the stored library: keep manual games and per-game user data
        public static List<Game> Merge(List<Game> old, List<Game> scanned)
        {
            var byId = old.GroupBy(g => g.Id).ToDictionary(g => g.Key, g => g.First());
            var result = new List<Game>();
            foreach (var g in scanned.GroupBy(x => x.Id).Select(x => x.First()))
            {
                if (byId.TryGetValue(g.Id, out var prev))
                {
                    if (prev.LastPlayed > g.LastPlayed) g.LastPlayed = prev.LastPlayed;   // newest of: launched here, or by the store
                    g.NoCoverFound = prev.NoCoverFound;
                    if (prev.CustomCover && File.Exists(prev.CoverPath ?? "")) { g.CoverPath = prev.CoverPath; g.CustomCover = true; }
                    else if (string.IsNullOrEmpty(g.CoverPath) && File.Exists(prev.CoverPath ?? "")) g.CoverPath = prev.CoverPath;
                }
                result.Add(g);
            }
            result.AddRange(old.Where(g => g.Manual));
            return result;
        }
    }
}
