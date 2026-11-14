using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SmartFolderScanner.Core
{
    /// <summary>
    /// Turns Steam user tags (vote-ordered) or IGDB genres/themes into a short list of descriptive categories,
    /// in one shared vocabulary.
    /// </summary>
    public static class CategoryBuilder
    {
        /// <summary>Tags that describe how a game plays with others, looks or feels, rather than what kind of game it is.</summary>
        private static readonly HashSet<string> NotDescriptive = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Singleplayer", "Multiplayer", "Co-op", "Online Co-Op", "Local Co-Op", "Local Multiplayer", "PvP", "Online PvP",
            "PvE", "Split Screen", "Indie", "Early Access", "Free to Play", "Great Soundtrack", "Soundtrack", "Atmospheric",
            "Difficult", "Replay Value", "Beautiful", "Funny", "Cute", "Relaxing", "Cozy", "Family Friendly", "Addictive",
            "Classic", "Masterpiece", "Moddable", "Controller", "3D", "2D", "2.5D", "First-Person", "Third Person", "Top-Down",
            "Isometric", "Realistic", "Stylized", "Colorful", "Pixel Graphics", "Story Rich", "Short", "Casual", "VR",
            "Choices Matter", "Multiple Endings", "Nudity", "Sexual Content", "Mature", "Violent", "Gore", "Blood",
            "Female Protagonist", "Cartoony", "Cartoon", "Comedy", "Dark Humor", "Dark", "Fast-Paced", "Old School",
            "Retro", "Nostalgia", "Hand-drawn", "Cinematic", "Minimalist", "Emotional", "Comic Book", "Benchmark",
            "Software", "Utilities", "Kids", "Non-fiction", "Drama", "Erotic", "Immersive", "Lore-Rich", "Epic",
            "Character Customization", "Inventory Management", "Physics", "Logic", "Score Attack", "Procedural Generation",
            "Mod", "Steam Workshop", "Remake", "Remaster", "Sequel", "Episodic", "1980s", "1990's",
            // Steam tags that are widely mis-applied or say nothing about the kind of game
            "Immersive Sim", "Tutorial", "Asynchronous Multiplayer", "Combat", "Artificial Intelligence", "Gambling"
        };

        /// <summary>IGDB (via Playnite's IGDB plugin) names mapped onto the Steam tag vocabulary.</summary>
        private static readonly Dictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Real Time Strategy (RTS)"] = "RTS",
            ["Turn-based strategy (TBS)"] = "Turn-Based Strategy",
            ["Role-playing (RPG)"] = "RPG",
            ["Simulator"] = "Simulation",
            ["Hack and slash/Beat 'em up"] = "Hack and Slash",
            ["Point-and-click"] = "Point & Click",
            ["Card & Board Game"] = "Card Game",
            ["Quiz/Trivia"] = "Trivia",
            ["Platform"] = "Platformer",
            ["Sport"] = "Sports",
            ["Science fiction"] = "Sci-fi",
            ["Warfare"] = "War",
            ["Open world"] = "Open World",
            ["4X (explore, expand, exploit, and exterminate)"] = "4X",
            ["Business"] = "Management",
            ["Massively Multiplayer Online (MMO)"] = "Massively Multiplayer",
        };

        public static string Canonical(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            name = name.Trim();
            if (Aliases.TryGetValue(name, out var alias)) return alias;
            // "Something (ABBR)" -> "Something"
            return Regex.Replace(name, @"\s*\([^)]*\)\s*$", "").Trim();
        }

        /// <param name="ranked">Most relevant first (Steam tags are already vote-ordered; IGDB: genres then themes).</param>
        public static List<string> Build(IEnumerable<string> ranked, int max)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in ranked ?? Enumerable.Empty<string>())
            {
                var name = Canonical(raw);
                if (string.IsNullOrEmpty(name) || NotDescriptive.Contains(name) || !seen.Add(name)) continue;
                result.Add(name);
                if (result.Count >= max) break;
            }

            return result;
        }
    }
}
