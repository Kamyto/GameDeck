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

        // SteamGridDB refuses the key or gets too many requests: the answer is the same for every game
        sealed class RefusedException : HttpRequestException
        {
            public RefusedException(System.Net.HttpStatusCode code) : base($"SteamGridDB refused the request ({(int)code})", null, code) { }
        }

        public static async Task FetchMissing(List<Game> games, string key, Action<Game, string> onCover)
        {
            int lost = 0;
            foreach (var g in games)
            {
                if (File.Exists(g.CoverPath)) continue;     // it got one meanwhile
                try
                {
                    onCover(g, await FetchOne(g, key));
                    lost = 0;
                }
                catch (RefusedException) { break; }
                catch (Exception ex) when (ex is HttpRequestException { StatusCode: null } or OperationCanceledException)
                {
                    if (++lost >= 3) break;   // no connection, three times in a row: the other games wait for the next time too
                }
                catch { lost = 0; /* network error: try again next time */ }
            }
        }

        public static async Task<string> FetchOne(Game g, string key)
        {
            string url = null;
            if (!string.IsNullOrEmpty(g.CoverGameId))
                url = await FirstGrid($"grids/game/{g.CoverGameId}", key);
            if (url == null && !string.IsNullOrEmpty(g.SteamAppId))
                url = await FirstGrid($"grids/steam/{g.SteamAppId}", key);
            if (url == null)
            {
                // an installed app may not be a game at all: "Photos" must not get the cover of one
                var game = await FindGame(g.Name, key, sameName: g.IconPath != null);
                if (game != null) url = await FirstGrid($"grids/game/{game.Id}", key);
            }
            return url == null ? null : await Save(url, SafeName(g.Id), CancellationToken.None);
        }

        // Straight to the disk, so the picture never sits in memory, and with its name only once it is whole
        static async Task<string> Save(string url, string name, CancellationToken ct)
        {
            Directory.CreateDirectory(Storage.CoverDir);
            bool local = File.Exists(url);
            var ext = Path.GetExtension(local ? url : new Uri(url).AbsolutePath);
            if (string.IsNullOrEmpty(ext) || ext.Length > 5) ext = ".jpg";
            var file = Path.Combine(Storage.CoverDir, name + ext);
            if (local) { File.Copy(url, file, true); return file; }
            var part = file + ".part";
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(Http.Timeout);        // (Http's own limit ends when the answer starts)
                using (var res = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, limit.Token))
                {
                    res.EnsureSuccessStatusCode();
                    await using var to = File.Create(part);
                    await res.Content.CopyToAsync(to, limit.Token);
                }
                File.Move(part, file, true);
                return file;
            }
            catch { try { File.Delete(part); } catch { } throw; }
        }

        static async Task<JsonDocument> Get(string path, string key, CancellationToken ct = default)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, Api + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var res = await Http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                // "Not found" is an answer. A refused key, too many requests or a fault of the server isn't:
                // taken as one, it marked the games as "without a cover" for good
                int code = (int)res.StatusCode;
                if (code is 401 or 403 or 429) throw new RefusedException(res.StatusCode);
                if (code is 408 or >= 500) res.EnsureSuccessStatusCode();
                return null;
            }
            return await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), default, ct);
        }

        // The items of an answer, each read by pick (null: skipped)
        static async Task<List<T>> Items<T>(string path, string key, CancellationToken ct, Func<JsonElement, T> pick) where T : class
        {
            var list = new List<T>();
            using var doc = await Get(path, key, ct);
            if (doc == null || !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return list;
            foreach (var e in data.EnumerateArray())
                if (pick(e) is { } item) list.Add(item);
            return list;
        }

        static string Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

        const string Vertical = "?dimensions=600x900,342x482,660x930&types=static";

        static async Task<string> FirstGrid(string path, string key) =>
            (await Items(path + Vertical, key, default, e => Text(e, "url"))).FirstOrDefault();

        // ---- the games SteamGridDB knows ----

        public sealed record Known(string Id, string Name, int? Year);

        public static async Task<List<Known>> FindGames(string name, string key, CancellationToken ct = default)
        {
            name = CleanName(name);
            if (name.Length == 0) return new List<Known>();
            return await Items("search/autocomplete/" + Uri.EscapeDataString(name), key.Trim(), ct, e =>
            {
                if (!e.TryGetProperty("id", out var id) || Text(e, "name") is not { } title) return null;
                int? year = e.TryGetProperty("release_date", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt64(out long s) && s is > 0 and < 32503680000
                    ? DateTimeOffset.FromUnixTimeSeconds(s).Year : null;
                return new Known(id.GetRawText(), title, year);
            });
        }

        // The game with this name, written the same or almost. Without one: the first result, or nothing if it must be the same name
        static async Task<Known> FindGame(string name, string key, CancellationToken ct = default, bool sameName = false)
        {
            var found = await FindGames(name, key, ct);
            var best = WithName(found, name);
            if (best != null) return best;
            var plain = Plain(name);
            if ((sameName || found.Count == 0) && plain.Length > 0 && !plain.Equals(CleanName(name), StringComparison.OrdinalIgnoreCase))
            {
                var more = await FindGames(plain, key, ct);    // "Skyrim - Special Edition (x64)" may be known just as "Skyrim"
                best = WithName(more, name);
                if (found.Count == 0) found = more;
            }
            return best ?? (sameName ? null : found.FirstOrDefault());
        }

        static Known WithName(List<Known> games, string name)
        {
            name = CleanName(name);
            var same = SameKey(name);
            return games.FirstOrDefault(g => CleanName(g.Name).Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? games.FirstOrDefault(g => same.Length > 0 && SameKey(g.Name) == same);
        }

        static readonly string[] Roman = { "ii", "iii", "iv", "v", "vi", "vii", "viii", "ix" };     // ("x" is more often a letter)

        // What two spellings of the same name have in common: "The Witcher® III - Wild Hunt" and "Witcher 3: Wild Hunt"
        static string SameKey(string name)
        {
            var words = Plain(name).Split(' ').Select(w => Array.IndexOf(Roman, w) is var i and >= 0 ? (i + 2).ToString() : w).ToList();
            if (words.Count > 1 && words[0] == "the") words.RemoveAt(0);
            return string.Concat(words);
        }

        // Small letters without accents, signs, what is in brackets and the edition at the end ("… Definitive Edition")
        static string Plain(string name)
        {
            var s = Regex.Replace(CleanName(name), @"[\(\[][^\)\]]*[\)\]]", " ").Normalize(System.Text.NormalizationForm.FormD);
            s = Regex.Replace(s, @"[\p{Mn}'’]", "").ToLowerInvariant().Replace("&", " and ");
            s = Regex.Replace(s, @"[^\p{L}\p{N}+]+", " ").Trim();
            return Regex.Replace(s, @"(?<=\S)\s(game of the year|goty)( edition)?$|(?<=\S)\s\S+ edition$", "");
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
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (OperationCanceledException) { break; }   // timed out: the other address is on the same server
                        catch { }
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(key)) return list;   // SteamGridDB needs the key
            key = key.Trim();
            int official = list.Count;
            try
            {
                if (!string.IsNullOrEmpty(g.CoverGameId)) await AddGrids(list, $"grids/game/{g.CoverGameId}", key, ct);
                if (list.Count == official && !string.IsNullOrEmpty(g.SteamAppId)) await AddGrids(list, $"grids/steam/{g.SteamAppId}", key, ct);
                if (list.Count == official && await FindGame(g.Name, key, ct) is { } game) await AddGrids(list, $"grids/game/{game.Id}", key, ct);
            }
            catch when (list.Count > 0 && !ct.IsCancellationRequested) { /* SteamGridDB can't be reached: the official cover can still be chosen */ }
            return list;
        }

        // The same for any name, written in the search field of the page. Game: the one the covers are of, or null
        public static async Task<(Known Game, List<Choice> Covers)> SearchChoices(string name, string key, CancellationToken ct)
        {
            var list = new List<Choice>();
            var game = await FindGame(name, key, ct);
            if (game != null) await AddGrids(list, $"grids/game/{game.Id}", key.Trim(), ct);
            return (game, list);
        }

        static async Task AddGrids(List<Choice> list, string path, string key, CancellationToken ct)
        {
            foreach (var c in await Items(path + Vertical + "&nsfw=false", key, ct, e => Text(e, "url") is { } url ? new Choice { Url = url, ThumbUrl = Text(e, "thumb") ?? url } : null))
                if (!list.Any(x => x.Url == c.Url)) list.Add(c);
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
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return null; }
        }

        // The small picture of a choice
        public static async Task<byte[]> Download(string url, CancellationToken ct)
        {
            if (File.Exists(url)) return await File.ReadAllBytesAsync(url, ct);
            try { return await Http.GetByteArrayAsync(url, ct); }
            catch (HttpRequestException) { return await Http.GetByteArrayAsync(url, ct); }    // a connection dropped once must not leave an empty cover
        }

        // Saves the chosen cover next to the others (new name each time, so no stale thumbnail is reused)
        public static Task<string> SaveChoice(Game g, string url, CancellationToken ct) =>
            Save(url, $"{SafeName(g.Id)}_custom_{DateTime.Now:yyyyMMddHHmmss}", ct);

        public static async Task<bool> TestKey(string key)
        {
            try { using var doc = await Get("search/autocomplete/portal", key.Trim()); return doc != null; }
            catch { return false; }
        }

        static string CleanName(string n) =>
            Regex.Replace(n ?? "", @"[™®©]", "").Trim();

        static string SafeName(string s) =>
            Regex.Replace(s, @"[^A-Za-z0-9_.-]", "_");
    }
}
