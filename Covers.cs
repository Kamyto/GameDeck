using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace GameDeck
{
    // Downloads vertical covers (600x900) from SteamGridDB
    public static class Covers
    {
        static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        const string Api = "https://www.steamgriddb.com/api/v2/";

        public static async Task<int> FetchMissing(IEnumerable<Game> games, string apiKey, Action<Game, string> onCover)
        {
            if (string.IsNullOrWhiteSpace(apiKey)) return 0;
            Directory.CreateDirectory(Storage.CoverDir);
            int found = 0;
            foreach (var g in games.ToList())
            {
                if (!string.IsNullOrEmpty(g.CoverPath) && File.Exists(g.CoverPath)) continue;
                if (g.NoCoverFound) continue;
                try
                {
                    var path = await FetchOne(g, apiKey.Trim());
                    if (path != null) found++;
                    onCover(g, path);
                }
                catch { /* network error: try again next time */ }
            }
            return found;
        }

        static async Task<string> FetchOne(Game g, string key)
        {
            string url = null;
            if (!string.IsNullOrEmpty(g.SteamAppId))
                url = await FirstGrid($"grids/steam/{g.SteamAppId}", key);
            if (url == null)
            {
                var id = await SearchId(CleanName(g.Name), key);
                if (id != null) url = await FirstGrid($"grids/game/{id}", key);
            }
            if (url == null) return null;

            var ext = Path.GetExtension(new Uri(url).AbsolutePath);
            if (string.IsNullOrEmpty(ext) || ext.Length > 5) ext = ".jpg";
            var file = Path.Combine(Storage.CoverDir, SafeName(g.Id) + ext);
            var bytes = await Http.GetByteArrayAsync(url);
            await File.WriteAllBytesAsync(file, bytes);
            return file;
        }

        static async Task<JsonDocument> Get(string path, string key, CancellationToken ct = default)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, Api + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var res = await Http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;
            return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        }

        static async Task<string> FirstGrid(string path, string key)
        {
            using var doc = await Get(path + "?dimensions=600x900,342x482,660x930&types=static", key);
            if (doc == null || !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
            foreach (var e in data.EnumerateArray())
                if (e.TryGetProperty("url", out var u)) return u.GetString();
            return null;
        }

        static async Task<string> SearchId(string name, string key)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            using var doc = await Get("search/autocomplete/" + Uri.EscapeDataString(name), key);
            if (doc == null || !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
            foreach (var e in data.EnumerateArray())
                if (e.TryGetProperty("id", out var id)) return id.GetRawText();
            return null;
        }

        // ---- "Set cover": every vertical cover SteamGridDB has for a game ----

        public sealed class Choice
        {
            public string Url, ThumbUrl;   // web address or a file on this PC
            public bool Official;          // the game's own Steam cover
        }

        public static async Task<List<Choice>> ListChoices(Game g, string key, CancellationToken ct)
        {
            var list = new List<Choice>();
            var seen = new HashSet<string>();
            async Task Add(string path)
            {
                using var doc = await Get(path + "?dimensions=600x900,342x482,660x930&types=static&nsfw=false", key, ct);
                if (doc == null || !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return;
                foreach (var e in data.EnumerateArray())
                {
                    if (!e.TryGetProperty("url", out var u)) continue;
                    var url = u.GetString();
                    if (url == null || !seen.Add(url)) continue;
                    var thumb = e.TryGetProperty("thumb", out var t) ? t.GetString() : null;
                    list.Add(new Choice { Url = url, ThumbUrl = string.IsNullOrEmpty(thumb) ? url : thumb });
                }
            }
            // first: the official Steam cover (on this PC, else from Steam's servers)
            if (!string.IsNullOrEmpty(g.SteamAppId))
            {
                var local = Scanners.SteamOfficialCover(g.SteamAppId);
                if (local != null && File.Exists(local)) list.Add(new Choice { Url = local, ThumbUrl = local, Official = true });
                else
                {
                    var api = await SteamCapsuleUrl(g.SteamAppId, ct);
                    if (api != null) list.Add(new Choice { Url = api, ThumbUrl = api, Official = true });
                    else foreach (var url in new[] {
                        $"https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps/{g.SteamAppId}/library_600x900_2x.jpg",
                        $"https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps/{g.SteamAppId}/library_600x900.jpg" })
                    {
                        try
                        {
                            using var head = new HttpRequestMessage(HttpMethod.Head, url);
                            using var r = await Http.SendAsync(head, ct);
                            if (r.IsSuccessStatusCode) { list.Add(new Choice { Url = url, ThumbUrl = url, Official = true }); break; }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch { }
                    }
                }
                seen.UnionWith(list.Select(c => c.Url));
            }
            if (string.IsNullOrWhiteSpace(key)) return list;   // SteamGridDB needs the key
            key = key.Trim();
            int official = list.Count;
            if (!string.IsNullOrEmpty(g.SteamAppId)) await Add($"grids/steam/{g.SteamAppId}");
            if (list.Count == official)
            {
                var id = await SearchId(CleanName(g.Name), key);
                if (id != null) await Add($"grids/game/{id}");
            }
            return list;
        }

        // Steam's store service gives the current (hashed) address of the vertical library cover
        static async Task<string> SteamCapsuleUrl(string appId, CancellationToken ct)
        {
            try
            {
                var input = "{\"ids\":[{\"appid\":" + appId + "}],\"context\":{\"language\":\"english\",\"country_code\":\"US\"},\"data_request\":{\"include_assets\":true}}";
                var url = "https://api.steampowered.com/IStoreBrowseService/GetItems/v1?input_json=" + Uri.EscapeDataString(input);
                using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct));
                var item = doc.RootElement.GetProperty("response").GetProperty("store_items")[0];
                var assets = item.GetProperty("assets");
                var format = assets.GetProperty("asset_url_format").GetString();
                string file = null;
                foreach (var name in new[] { "library_capsule_2x", "library_capsule" })
                    if (assets.TryGetProperty(name, out var f)) { file = f.GetString(); break; }
                if (string.IsNullOrEmpty(format) || string.IsNullOrEmpty(file)) return null;
                return "https://shared.steamstatic.com/store_item_assets/" + format.Replace("${FILENAME}", file);
            }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
        }

        public static Task<byte[]> Download(string url, CancellationToken ct) =>
            File.Exists(url) ? File.ReadAllBytesAsync(url, ct) : Http.GetByteArrayAsync(url, ct);

        // Saves the chosen cover next to the others (new name each time, so no stale thumbnail is reused)
        public static async Task<string> SaveChoice(Game g, string url, CancellationToken ct)
        {
            Directory.CreateDirectory(Storage.CoverDir);
            var ext = Path.GetExtension(File.Exists(url) ? url : new Uri(url).AbsolutePath);
            if (string.IsNullOrEmpty(ext) || ext.Length > 5) ext = ".jpg";
            var file = Path.Combine(Storage.CoverDir, $"{SafeName(g.Id)}_custom_{DateTime.Now:yyyyMMddHHmmss}{ext}");
            var bytes = await Download(url, ct);
            await File.WriteAllBytesAsync(file, bytes, ct);
            return file;
        }

        public static async Task<bool> TestKey(string key)
        {
            try { using var doc = await Get("search/autocomplete/portal", key.Trim()); return doc != null; }
            catch { return false; }
        }

        static string CleanName(string n) =>
            Regex.Replace(n ?? "", @"[™®©]", "").Trim();

        public static string SafeName(string s) =>
            Regex.Replace(s, @"[^A-Za-z0-9_.-]", "_");
    }
}
