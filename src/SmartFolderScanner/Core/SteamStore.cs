using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace SmartFolderScanner.Core
{
    public sealed class SteamAppInfo
    {
        public int AppId { get; set; }
        public string Name { get; set; }
        public string CoverUrl { get; set; }
        public string BackgroundUrl { get; set; }
        public string IconUrl { get; set; }
        public string ShortDescription { get; set; }
        public List<string> Developers { get; set; } = new List<string>();
        public List<string> Publishers { get; set; } = new List<string>();
        public List<string> Genres { get; set; } = new List<string>();

        /// <summary>Steam user tags, most-voted first ("Base Building", "Colony Sim", "World War II"...).</summary>
        public List<string> Tags { get; set; } = new List<string>();
        public DateTime? ReleaseDate { get; set; }
        public string StoreUrl => $"https://store.steampowered.com/app/{AppId}/";
    }

    /// <summary>
    /// Keyless Steam store lookups: store search for the app id, IStoreBrowseService/GetItems for the
    /// (hashed) library artwork URLs, appdetails for genres. All calls are synchronous; callers run on a
    /// background thread.
    /// </summary>
    public sealed class SteamStore : IDisposable
    {
        private const string AssetBase = "https://shared.cloudflare.steamstatic.com/store_item_assets/";
        private readonly HttpClient http;

        public SteamStore()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SmartFolderScanner/1.0 (Playnite extension)");
        }

        public void Dispose() => http.Dispose();

        /// <summary>Finds the Steam app that is the same game as <paramref name="gameName"/>, or null.</summary>
        public SteamAppInfo Find(string gameName, out double matchScore)
        {
            matchScore = 0;
            foreach (var term in SearchTerms(gameName))
            {
                var hit = SteamMatcher.PickBest(gameName, Search(term), out var score);
                matchScore = Math.Max(matchScore, score);
                if (hit != null)
                {
                    matchScore = score;
                    return GetApp(hit.AppId) ?? new SteamAppInfo { AppId = hit.AppId, Name = hit.Name };
                }
            }

            return null;
        }

        private static IEnumerable<string> SearchTerms(string gameName)
        {
            yield return gameName;

            // Steam search is literal-ish: "Clive Barkers" will not always find "Clive Barker's", so also try without
            // edition suffixes / punctuation.
            var simpler = Regex.Replace(gameName, @"\s*[-:]\s*(complete|definitive|goty|game of the year|enhanced|deluxe|ultimate)\s+edition\s*$", "", RegexOptions.IgnoreCase);
            simpler = Regex.Replace(simpler, @"[^\w\s]", " ");
            simpler = Regex.Replace(simpler, @"\s+", " ").Trim();
            if (!simpler.Equals(gameName, StringComparison.OrdinalIgnoreCase))
            {
                yield return simpler;
            }

            var released = Regex.Replace(gameName, @"[\s\-:]+(playtest|closed beta|open beta|beta|alpha|early access)\s*$", "", RegexOptions.IgnoreCase);
            if (!released.Equals(gameName, StringComparison.OrdinalIgnoreCase) && !released.Equals(simpler, StringComparison.OrdinalIgnoreCase))
            {
                yield return released;
            }

            // Steam search does not stem: "The Boss Gangsters" finds nothing, "The Boss Gangster" finds the game
            var singular = Regex.Replace(released, @"\b(\w{4,}?[^s\W])s\b", "$1");
            if (!singular.Equals(released, StringComparison.OrdinalIgnoreCase) && !singular.Equals(gameName, StringComparison.OrdinalIgnoreCase))
            {
                yield return singular;
            }
        }

        private static Dictionary<int, string> tagNames;
        private static readonly object TagNamesLock = new object();

        /// <summary>Steam's tag id -> English name list (about 450 tags), fetched once per Playnite session.</summary>
        private Dictionary<int, string> TagNames()
        {
            lock (TagNamesLock)
            {
                if (tagNames != null) return tagNames;
                try
                {
                    var list = GetJson<TagListEnvelope>("https://api.steampowered.com/IStoreService/GetTagList/v1/?language=english");
                    var map = list?.Response?.Tags?.Where(t => !string.IsNullOrWhiteSpace(t.Name))
                        .GroupBy(t => t.TagId).ToDictionary(g => g.Key, g => g.First().Name);
                    if (map != null && map.Count > 0) tagNames = map; // only cache a good answer, retry next time otherwise
                    return map ?? new Dictionary<int, string>();
                }
                catch (Exception)
                {
                    return new Dictionary<int, string>();
                }
            }
        }

        public List<SteamSearchHit> Search(string term)
        {
            var url = "https://store.steampowered.com/api/storesearch/?l=english&cc=US&term=" + Uri.EscapeDataString(term);
            var resp = GetJson<SearchResponse>(url);
            return resp?.Items?.Select(i => new SteamSearchHit { AppId = i.Id, Name = i.Name, Type = i.Type }).ToList()
                   ?? new List<SteamSearchHit>();
        }

        public SteamAppInfo GetApp(int appId)
        {
            var input = "{\"ids\":[{\"appid\":" + appId + "}],\"context\":{\"language\":\"english\",\"country_code\":\"US\"}," +
                        "\"data_request\":{\"include_assets\":true,\"include_basic_info\":true,\"include_release\":true,\"include_tag_count\":20}}";
            var url = "https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json=" + Uri.EscapeDataString(input);
            var item = GetJson<GetItemsEnvelope>(url)?.Response?.StoreItems?.FirstOrDefault();
            if (item == null || item.Success != 1)
            {
                return null;
            }

            var info = new SteamAppInfo { AppId = appId, Name = item.Name };
            var a = item.Assets;
            if (a != null && !string.IsNullOrEmpty(a.AssetUrlFormat))
            {
                string Url(string file) => string.IsNullOrEmpty(file) ? null : AssetBase + a.AssetUrlFormat.Replace("${FILENAME}", file);
                info.CoverUrl = Url(a.LibraryCapsule2x) ?? Url(a.LibraryCapsule);
                info.BackgroundUrl = Url(a.LibraryHero2x) ?? Url(a.LibraryHero) ?? Url(a.RawPageBackground);
                if (!string.IsNullOrEmpty(a.CommunityIcon))
                {
                    info.IconUrl = $"https://cdn.cloudflare.steamstatic.com/steamcommunity/public/images/apps/{appId}/{a.CommunityIcon}.jpg";
                }
            }

            if (item.BasicInfo != null)
            {
                info.ShortDescription = item.BasicInfo.ShortDescription;
                info.Developers = item.BasicInfo.Developers?.Select(d => d.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList() ?? info.Developers;
                info.Publishers = item.BasicInfo.Publishers?.Select(d => d.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList() ?? info.Publishers;
            }

            if (item.Release != null && item.Release.SteamReleaseDate > 0)
            {
                info.ReleaseDate = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(item.Release.SteamReleaseDate).ToLocalTime().Date;
            }

            try
            {
                var details = GetJson<Dictionary<string, AppDetailsEntry>>(
                    $"https://store.steampowered.com/api/appdetails?l=english&appids={appId}&filters=genres");
                if (details != null && details.TryGetValue(appId.ToString(), out var d) && d?.Data?.Genres != null)
                {
                    info.Genres = d.Data.Genres.Select(g => g.Description).Where(g => !string.IsNullOrWhiteSpace(g)).ToList();
                }
            }
            catch (Exception)
            {
                // genres are optional
            }

            // Some games list no official genres (e.g. Lightyear Frontier). Steam's genre names also exist as user
            // tags, so fall back to those tags; other tags ("Farming Sim", "Mechs") are not genres and are ignored.
            if (item.TagIds != null)
            {
                var names = TagNames();
                info.Tags = item.TagIds.Where(names.ContainsKey).Select(t => names[t]).ToList();
            }

            if (info.Genres.Count == 0 && item.TagIds != null)
            {
                info.Genres = item.TagIds.Where(GenreTags.ContainsKey).Select(t => GenreTags[t]).Distinct().ToList();
            }

            return info;
        }

        /// <summary>Downloads a URL to a file; returns false on any failure.</summary>
        public bool Download(string url, string targetPath)
        {
            try
            {
                var bytes = Send(url, r => r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult());
                if (bytes == null || bytes.Length == 0) return false;
                File.WriteAllBytes(targetPath, bytes);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private T GetJson<T>(string url) where T : class
        {
            var body = Send(url, r => r.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            if (string.IsNullOrWhiteSpace(body)) return null;
            var ser = new DataContractJsonSerializer(typeof(T), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(body)))
            {
                return (T)ser.ReadObject(ms);
            }
        }

        private TResult Send<TResult>(string url, Func<HttpResponseMessage, TResult> read) where TResult : class
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                using (var resp = http.GetAsync(url).GetAwaiter().GetResult())
                {
                    if ((int)resp.StatusCode == 429 || (int)resp.StatusCode >= 500)
                    {
                        Thread.Sleep(1500 * (attempt + 1));
                        continue;
                    }

                    return resp.IsSuccessStatusCode ? read(resp) : null;
                }
            }

            return null;
        }

        // ------------------------------------------------------------------ DTOs

        [DataContract]
        private sealed class TagListEnvelope
        {
            [DataMember(Name = "response")] public TagListResponse Response { get; set; }
        }

        [DataContract]
        private sealed class TagListResponse
        {
            [DataMember(Name = "tags")] public List<TagName> Tags { get; set; }
        }

        [DataContract]
        private sealed class TagName
        {
            [DataMember(Name = "tagid")] public int TagId { get; set; }
            [DataMember(Name = "name")] public string Name { get; set; }
        }

        [DataContract]
        private sealed class SearchResponse
        {
            [DataMember(Name = "items")] public List<SearchItem> Items { get; set; }
        }

        [DataContract]
        private sealed class SearchItem
        {
            [DataMember(Name = "id")] public int Id { get; set; }
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "type")] public string Type { get; set; }
        }

        [DataContract]
        private sealed class GetItemsEnvelope
        {
            [DataMember(Name = "response")] public GetItemsResponse Response { get; set; }
        }

        [DataContract]
        private sealed class GetItemsResponse
        {
            [DataMember(Name = "store_items")] public List<StoreItem> StoreItems { get; set; }
        }

        [DataContract]
        private sealed class StoreItem
        {
            [DataMember(Name = "success")] public int Success { get; set; }
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "assets")] public Assets Assets { get; set; }
            [DataMember(Name = "basic_info")] public BasicInfo BasicInfo { get; set; }
            [DataMember(Name = "release")] public Release Release { get; set; }
            [DataMember(Name = "tagids")] public List<int> TagIds { get; set; }
        }

        /// <summary>Steam user-tag ids whose names are Steam's official genre names.</summary>
        private static readonly Dictionary<int, string> GenreTags = new Dictionary<int, string>
        {
            [19] = "Action", [21] = "Adventure", [597] = "Casual", [492] = "Indie", [128] = "Massively Multiplayer",
            [699] = "Racing", [122] = "RPG", [599] = "Simulation", [701] = "Sports", [9] = "Strategy",
            [493] = "Early Access", [113] = "Free To Play"
        };

        [DataContract]
        private sealed class Assets
        {
            [DataMember(Name = "asset_url_format")] public string AssetUrlFormat { get; set; }
            [DataMember(Name = "library_capsule")] public string LibraryCapsule { get; set; }
            [DataMember(Name = "library_capsule_2x")] public string LibraryCapsule2x { get; set; }
            [DataMember(Name = "library_hero")] public string LibraryHero { get; set; }
            [DataMember(Name = "library_hero_2x")] public string LibraryHero2x { get; set; }
            [DataMember(Name = "raw_page_background")] public string RawPageBackground { get; set; }
            [DataMember(Name = "community_icon")] public string CommunityIcon { get; set; }
        }

        [DataContract]
        private sealed class BasicInfo
        {
            [DataMember(Name = "short_description")] public string ShortDescription { get; set; }
            [DataMember(Name = "developers")] public List<NamedEntity> Developers { get; set; }
            [DataMember(Name = "publishers")] public List<NamedEntity> Publishers { get; set; }
        }

        [DataContract]
        private sealed class NamedEntity
        {
            [DataMember(Name = "name")] public string Name { get; set; }
        }

        [DataContract]
        private sealed class Release
        {
            [DataMember(Name = "steam_release_date")] public long SteamReleaseDate { get; set; }
        }

        [DataContract]
        private sealed class AppDetailsEntry
        {
            [DataMember(Name = "success")] public bool Success { get; set; }
            [DataMember(Name = "data")] public AppDetailsData Data { get; set; }
        }

        [DataContract]
        private sealed class AppDetailsData
        {
            [DataMember(Name = "genres")] public List<Genre> Genres { get; set; }
        }

        [DataContract]
        private sealed class Genre
        {
            [DataMember(Name = "description")] public string Description { get; set; }
        }
    }
}
