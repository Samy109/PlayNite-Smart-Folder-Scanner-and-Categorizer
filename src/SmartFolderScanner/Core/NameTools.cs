using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartFolderScanner.Core
{
    /// <summary>
    /// Name normalisation, tokenising and fuzzy comparison between a game folder name
    /// and an executable / product name.
    /// </summary>
    public static class NameTools
    {
        private static readonly Dictionary<string, string> Roman = new Dictionary<string, string>
        {
            ["i"] = "1", ["ii"] = "2", ["iii"] = "3", ["iv"] = "4", ["v"] = "5",
            ["vi"] = "6", ["vii"] = "7", ["viii"] = "8", ["ix"] = "9", ["x"] = "10",
            ["xi"] = "11", ["xii"] = "12", ["xiii"] = "13", ["xiv"] = "14", ["xv"] = "15"
        };

        private static readonly HashSet<string> StopWords = new HashSet<string>
        {
            "the", "of", "a", "an", "and", "to", "in", "on", "for"
        };

        /// <summary>Tokens that appear in executable names but say nothing about which game it is.</summary>
        private static readonly HashSet<string> ExeNoiseTokens = new HashSet<string>
        {
            "win", "win32", "win64", "x64", "x86", "64", "32", "86", "shipping", "bit", "64bit", "32bit",
            "dx9", "dx10", "dx11", "dx12", "d3d9", "d3d11", "d3d12", "vulkan", "vk", "opengl", "gl",
            "steam", "gog", "epic", "eos", "egs", "retail", "release", "final", "client", "exe", "x"
        };

        // ---------------------------------------------------------------- tokenising

        /// <summary>Splits on punctuation, camelCase and letter/digit boundaries; lower-cases; roman numerals become digits.</summary>
        public static List<string> Tokenize(string text, bool convertRoman = true)
        {
            var tokens = new List<string>();
            if (string.IsNullOrWhiteSpace(text))
            {
                return tokens;
            }

            text = RemoveDiacritics(text).Replace("'", "").Replace("’", "");
            foreach (Match chunk in Regex.Matches(text, "[A-Za-z0-9]+"))
            {
                // camelCase, ACRONYMWord and letter/digit splits
                var parts = Regex.Matches(chunk.Value, "[A-Z]+(?=[A-Z][a-z])|[A-Z]?[a-z]+|[A-Z]+|[0-9]+");
                foreach (Match p in parts)
                {
                    var t = p.Value.ToLowerInvariant();

                    // A roman numeral is only trusted when it stands alone ("Diablo III", "Schedule I") or is an
                    // upper-case run inside a word ("DiabloIII64"). "x64" or "FoV2" must not turn into numbers.
                    var standalone = p.Length == chunk.Length;
                    var upperRun = p.Length >= 2 && p.Value.All(char.IsUpper);
                    if (convertRoman && (standalone || upperRun) && Roman.TryGetValue(t, out var digit))
                    {
                        t = digit;
                    }

                    tokens.Add(t);
                }
            }

            return tokens;
        }

        /// <summary>Lower-case alphanumeric-only form used for strict equality checks.</summary>
        public static string Normalize(string text)
        {
            return string.Concat(Tokenize(text));
        }

        public static string RemoveDiacritics(string text)
        {
            var formD = text.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(formD.Length);
            foreach (var c in formD)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(c);
                }
            }

            return sb.ToString().Normalize(NormalizationForm.FormC);
        }

        private static string Acronym(IEnumerable<string> tokens)
        {
            var sb = new StringBuilder();
            foreach (var t in tokens)
            {
                if (t.Length == 0) continue;
                sb.Append(char.IsDigit(t[0]) ? t : t[0].ToString());
            }

            return sb.ToString();
        }

        // ---------------------------------------------------------------- similarity

        /// <summary>
        /// How strongly does <paramref name="candidate"/> (an exe stem, product name...) refer to the game called
        /// <paramref name="gameName"/>? 0 = unrelated, 1 = identical.
        /// </summary>
        public static double Similarity(string gameName, string candidate, bool ignoreExeNoise = true)
        {
            var gameTokens = Tokenize(gameName);
            var rawCandTokens = Tokenize(candidate);
            if (gameTokens.Count == 0 || rawCandTokens.Count == 0)
            {
                return 0;
            }

            var gameSet = new HashSet<string>(gameTokens);
            var candTokens = ignoreExeNoise
                ? rawCandTokens.Where(t => !ExeNoiseTokens.Contains(t) || gameSet.Contains(t)).ToList()
                : rawCandTokens;
            if (candTokens.Count == 0)
            {
                return 0;
            }

            var g = string.Concat(gameTokens);
            var c = string.Concat(candTokens);
            var best = 0.0;

            // 1. identical once punctuation / case / numerals are normalised
            if (g == c)
            {
                return 1.0;
            }

            // 2. one contains the other ("CasinoEmpire" in "Hoyle Casino Empire", "Deadzone" in "Deadzone Rogue")
            var shorter = g.Length < c.Length ? g : c;
            var longer = g.Length < c.Length ? c : g;
            if (shorter.Length >= 4 && longer.Contains(shorter))
            {
                var ratio = (double)shorter.Length / longer.Length;
                best = Math.Max(best, (longer.StartsWith(shorter) ? 0.62 : 0.55) + 0.35 * ratio);
            }

            // 3. acronyms: "TS4" = The Sims 4, "RTV" = Road to Vostok, "wic" = World in Conflict (Complete Edition)
            var acronyms = new[]
            {
                Acronym(gameTokens),
                Acronym(gameTokens.Where(t => !StopWords.Contains(t)))
            }.Where(a => a.Length >= 2).Distinct().ToList();

            foreach (var acr in acronyms)
            {
                if (c == acr)
                {
                    best = Math.Max(best, 0.88);
                }
                else if (c.Length >= 2 && acr.StartsWith(c))
                {
                    best = Math.Max(best, 0.6 + 0.25 * c.Length / acr.Length);
                }

                // first exe token is the acronym and the rest are generic ("AFFGame", "TS4_x64")
                if (candTokens.Count > 1 && candTokens[0].Length >= 2 && candTokens[0] == acr)
                {
                    best = Math.Max(best, 0.75);
                }
            }

            // 4. token coverage, where a candidate token may also be the acronym of a run of game tokens ("SupremeRulerCW")
            var matched = 0;
            var coveredGame = new HashSet<int>();
            foreach (var ct in candTokens)
            {
                var hit = false;
                for (var i = 0; i < gameTokens.Count && !hit; i++)
                {
                    var gt = gameTokens[i];
                    if (gt == ct || (ct.Length >= 4 && gt.StartsWith(ct)) || (gt.Length >= 4 && ct.StartsWith(gt)))
                    {
                        hit = true;
                        coveredGame.Add(i);
                    }
                }

                if (!hit && ct.Length >= 2 && ct.All(char.IsLetter))
                {
                    for (var i = 0; i + ct.Length <= gameTokens.Count && !hit; i++)
                    {
                        var run = gameTokens.Skip(i).Take(ct.Length).ToList();
                        if (Acronym(run) == ct)
                        {
                            hit = true;
                            for (var k = 0; k < ct.Length; k++) coveredGame.Add(i + k);
                        }
                    }
                }

                if (hit) matched++;
            }

            if (matched > 0)
            {
                var candCoverage = (double)matched / candTokens.Count;
                var significantGame = gameTokens.Select((t, i) => new { t, i }).Where(x => !StopWords.Contains(x.t)).ToList();
                var gameCoverage = significantGame.Count == 0
                    ? 0
                    : (double)significantGame.Count(x => coveredGame.Contains(x.i)) / significantGame.Count;
                best = Math.Max(best, 0.5 * candCoverage + 0.45 * gameCoverage);
            }

            // 5. character bigram similarity as a fallback for near-misses ("openrct2" vs "openrc2")
            best = Math.Max(best, 0.9 * Dice(g, c));

            return Math.Min(best, 0.99);
        }

        private static double Dice(string a, string b)
        {
            if (a.Length < 2 || b.Length < 2)
            {
                return 0;
            }

            var bigrams = new Dictionary<string, int>();
            for (var i = 0; i < a.Length - 1; i++)
            {
                var bg = a.Substring(i, 2);
                bigrams.TryGetValue(bg, out var n);
                bigrams[bg] = n + 1;
            }

            var hits = 0;
            for (var i = 0; i < b.Length - 1; i++)
            {
                var bg = b.Substring(i, 2);
                if (bigrams.TryGetValue(bg, out var n) && n > 0)
                {
                    hits++;
                    bigrams[bg] = n - 1;
                }
            }

            return 2.0 * hits / (a.Length - 1 + b.Length - 1);
        }
    }
}
