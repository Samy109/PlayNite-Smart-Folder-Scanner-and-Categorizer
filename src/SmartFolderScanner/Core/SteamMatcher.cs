using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SmartFolderScanner.Core
{
    public sealed class SteamSearchHit
    {
        public int AppId { get; set; }
        public string Name { get; set; }
        public string Type { get; set; } = "app";
    }

    /// <summary>Picks the Steam store entry that is really the same game, or nothing.</summary>
    public static class SteamMatcher
    {
        private static readonly Regex NonGame = new Regex(
            @"\b(demo|soundtrack|ost|dlc|season pass|artbook|art book|playtest|dedicated server|sdk|editor|bundle|upgrade|pack)\b",
            RegexOptions.IgnoreCase);

        private static readonly Regex PreReleaseSuffix = new Regex(
            @"[\s\-:]+(playtest|closed beta|open beta|beta|alpha|early access)\s*$", RegexOptions.IgnoreCase);

        public const double AcceptThreshold = 0.82;

        public static SteamSearchHit PickBest(string gameName, IEnumerable<SteamSearchHit> hits, out double score)
        {
            // "ZERO Sievert 2 Playtest" is the playtest build of the store game "ZERO Sievert 2"
            gameName = PreReleaseSuffix.Replace(gameName, "");
            var wanted = NameTools.Normalize(gameName);
            var wantedIsNonGame = NonGame.IsMatch(gameName);
            var wantedLoose = Loose(gameName);
            SteamSearchHit best = null;
            var bestScore = 0.0;

            // never match "X Demo" / "X Soundtrack" to the game X (unless the folder itself is a demo/playtest)
            var eligible = (hits ?? Enumerable.Empty<SteamSearchHit>())
                .Select((h, i) => new { h, rank = i + 1 })
                .Where(x => x.h != null && !string.IsNullOrWhiteSpace(x.h.Name) &&
                            string.Equals(x.h.Type ?? "app", "app", StringComparison.OrdinalIgnoreCase) &&
                            (wantedIsNonGame || !NonGame.IsMatch(x.h.Name)))
                .ToList();

            // How many results share each "Title" of a "Title: Subtitle" name. One means the subtitle is just this
            // game's full name; several ("Fallout: New Vegas", "Fallout: A Post Nuclear...") means a series.
            var colonTitles = eligible
                .Select(x => ColonTitle(x.h.Name))
                .Where(t => t != null)
                .GroupBy(t => t)
                .ToDictionary(g => g.Key, g => g.Count());

            foreach (var x in eligible)
            {
                var h = x.h;
                var rank = x.rank;
                var norm = NameTools.Normalize(h.Name);

                // "Doom" is not "DOOM 64", "Sudden Strike 5" is not "Sudden Strike 4"
                if (Numbers(norm) != Numbers(wanted)) continue;

                double candidateScore;
                if (norm == wanted)
                {
                    candidateScore = 1.0;
                }
                else
                {
                    candidateScore = Strip(norm) == Strip(wanted) ? 0.95 : Symmetric(gameName, h.Name);

                    // "HackHub - Ultimate Hacker Simulator": the store name is the game name plus a " - " tagline.
                    // Only " - " counts; "X: Something" is usually a sequel or spin-off.
                    var dash = h.Name.IndexOf(" - ", StringComparison.Ordinal);
                    if (dash > 0 && Loose(h.Name.Substring(0, dash)) == wantedLoose)
                    {
                        candidateScore = Math.Max(candidateScore, 0.9);
                    }

                    // only a plural/singular difference: "The Boss Gangsters" vs "The Boss Gangster"
                    if (Loose(h.Name) == wantedLoose)
                    {
                        candidateScore = Math.Max(candidateScore, 0.95);
                    }

                    // "The Boss Gangster: Criminal Empire" for a folder called "The Boss Gangsters", but only when no
                    // other result shares that title (otherwise it is a series and the subtitle picks the game)
                    var title = ColonTitle(h.Name);
                    if (title != null && title == wantedLoose && colonTitles[title] == 1)
                    {
                        candidateScore = Math.Max(candidateScore, 0.86);
                    }
                }

                candidateScore -= 0.01 * (rank - 1); // Steam's own ordering is a tie-breaker

                if (candidateScore > bestScore)
                {
                    bestScore = candidateScore;
                    best = h;
                }
            }

            score = bestScore;
            return bestScore >= AcceptThreshold ? best : null;
        }

        /// <summary>Normalised name that ignores plural "s" endings ("gangsters" = "gangster", "boss" stays "boss").</summary>
        public static string Loose(string text)
        {
            return string.Concat(NameTools.Tokenize(text).Select(t =>
                t.Length > 3 && t.EndsWith("s") && !t.EndsWith("ss") ? t.Substring(0, t.Length - 1) : t));
        }

        private static string ColonTitle(string storeName)
        {
            var colon = storeName.IndexOf(':');
            return colon > 0 ? Loose(storeName.Substring(0, colon)) : null;
        }

        private static double Symmetric(string a, string b)
        {
            // Both directions must agree, otherwise "Doom" would match "Doom Eternal".
            return Math.Min(NameTools.Similarity(a, b, false), NameTools.Similarity(b, a, false));
        }

        private static string Numbers(string normalized)
        {
            return string.Join(",", Regex.Matches(normalized, "[0-9]+").Cast<Match>().Select(m => m.Value.TrimStart('0')));
        }

        private static string Strip(string normalized)
        {
            // Edition suffixes that commonly differ between a folder name and the store name
            // "Blitzkrieg" is sold on Steam as "Blitzkrieg Anthology" (the game plus its expansions)
            return Regex.Replace(normalized, "(complete|definitive|goty|gameoftheyear|enhanced|remastered|deluxe|ultimate|anniversary)?edition$|remastered$|(complete)?(anthology|collection)$", "");
        }
    }
}
