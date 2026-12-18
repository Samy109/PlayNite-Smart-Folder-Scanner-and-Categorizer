using System;
using System.Collections.Generic;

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

        internal static SteamAppInfo From(AppDto d)
        {
            if (d == null) return null;
            return new SteamAppInfo
            {
                AppId = d.AppId,
                Name = d.Name,
                CoverUrl = d.CoverUrl,
                BackgroundUrl = d.BackgroundUrl,
                IconUrl = d.IconUrl,
                ShortDescription = d.ShortDescription,
                Developers = d.Developers ?? new List<string>(),
                Publishers = d.Publishers ?? new List<string>(),
                Genres = d.Genres ?? new List<string>(),
                Tags = d.Tags ?? new List<string>(),
                ReleaseDate = d.ReleaseDate.HasValue
                    ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(d.ReleaseDate.Value).ToLocalTime().Date
                    : (DateTime?)null
            };
        }
    }

    /// <summary>
    /// Keyless Steam store lookups (search, library artwork, genres, tags). The Rust engine does the HTTP work and
    /// the matching; callers run on a background thread.
    /// </summary>
    public sealed class SteamStore : IDisposable
    {
        public void Dispose()
        {
            // the engine process is shared and lives for the whole Playnite session
        }

        /// <summary>Finds the Steam app that is the same game as <paramref name="gameName"/>, or null.</summary>
        public SteamAppInfo Find(string gameName, out double matchScore)
        {
            var reply = RustEngine.Call<SteamReply>("steam", "--name", gameName);
            matchScore = reply.Score;
            return reply.Found ? SteamAppInfo.From(reply.App) : null;
        }

        public SteamAppInfo GetApp(int appId)
        {
            var reply = RustEngine.Call<SteamReply>("steam-app", "--id", appId.ToString());
            return reply.Found ? SteamAppInfo.From(reply.App) : null;
        }

        /// <summary>Downloads a URL to a file; returns false on any failure.</summary>
        public bool Download(string url, string targetPath)
        {
            try
            {
                return RustEngine.Call<OkReply>("download", "--url", url, "--out", targetPath).Ok;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
