using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace SmartFolderScanner.Core
{
    /// <summary>
    /// Turns a game folder name into a display name. The folder name is the source of truth; this only strips
    /// release-group / repack / version noise that people (and download tools) bolt onto folder names.
    /// </summary>
    public static class GameNameCleaner
    {
        private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        private static readonly string[] Repackers =
        {
            "igruha", "fitgirl", "fit girl", "dodi", "xatab", "elamigos", "kaos", "chovka", "decepticon", "r.g. mechanics",
            "mechanics", "r.g mechanics", "gnarly", "tinyrepacks", "masquerade", "darcktmz", "corepack", "elamigos"
        };

        private static readonly string[] SceneGroups =
        {
            "codex", "skidrow", "plaza", "rune", "tenoke", "flt", "fairlight", "doge", "empress", "razor1911", "razor",
            "goldberg", "hoodlum", "cpy", "reloaded", "prophet", "darksiders", "tinyiso", "simplex", "p2p", "elamigos",
            "gog", "steamrip", "repack", "portable", "multi\\d+", "x64", "x86", "win64", "win32"
        };

        public static string Clean(string folderName)
        {
            if (string.IsNullOrWhiteSpace(folderName))
            {
                return folderName;
            }

            var name = folderName.Trim();

            // dots/underscores used as spaces ("Road.to.Vostok", "Half_Sword") — only when there are no real spaces
            if (!name.Contains(" ") && Regex.IsMatch(name, "[._]"))
            {
                name = Regex.Replace(name, @"(?<=\D)[._]|[._](?=\D)", " ");
            }
            else
            {
                name = name.Replace('_', ' ');
            }

            // [anything] and {anything} are always tags
            name = Regex.Replace(name, @"\[[^\]]*\]|\{[^}]*\}", " ", Opt);

            // (tags) only when they look like release info or a year; other parentheses (real subtitles) are kept
            name = Regex.Replace(name,
                @"\((?=[^)]*(repack|gog|steam|rip|v\d|build|update|multi|portable|edition by|by |" + string.Join("|", Repackers.Select(Regex.Escape)) + @"|\d{4}))[^)]*\)",
                " ", Opt);

            // " by Igruha", " - FitGirl Repack"
            name = Regex.Replace(name, @"[\s\-]+(by\s+)?(" + string.Join("|", Repackers.Select(Regex.Escape)) + @")(\s+repack)?\s*$", "", Opt);

            // trailing version / build numbers: "v1.2.3", "Build 12345", "1.0.4b", "Early Access 0.3"
            for (var i = 0; i < 3; i++)
            {
                var before = name;
                name = Regex.Replace(name, @"[\s\-]+(v|ver\.?|version\s*)\d+([._]\d+)*[a-z]?(\s*(hotfix|fix|patch)\s*\d*)?\s*$", "", Opt);
                name = Regex.Replace(name, @"[\s\-]+(build|b)\s*\.?\s*\d{3,}\s*$", "", Opt);
                name = Regex.Replace(name, @"[\s\-]+\d+\.\d+(\.\d+)*[a-z]?\s*$", "", Opt);

                // trailing scene/store tags: "-CODEX", " GOG", ".Repack"
                name = Regex.Replace(name, @"[\s\-.]+(" + string.Join("|", SceneGroups) + @")\s*$", "", Opt);
                if (name == before) break;
            }

            name = Regex.Replace(name, @"\s{2,}", " ").Trim(' ', '-', '.', ',');

            // never "clean" a name into nothing
            return string.IsNullOrWhiteSpace(name) ? folderName.Trim() : name;
        }
    }
}
