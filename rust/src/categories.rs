//! Turns Steam user tags (vote-ordered) or IGDB genres/themes into a short list of descriptive categories,
//! in one shared vocabulary.

use fancy_regex::Regex;
use std::collections::{HashMap, HashSet};
use std::sync::LazyLock;

/// Tags that describe how a game plays with others, looks or feels, rather than what kind of game it is.
static NOT_DESCRIPTIVE: LazyLock<HashSet<String>> = LazyLock::new(|| {
    [
        "Singleplayer", "Multiplayer", "Co-op", "Online Co-Op", "Local Co-Op", "Local Multiplayer",
        "PvP", "Online PvP", "PvE", "Split Screen", "Indie", "Early Access", "Free to Play",
        "Great Soundtrack", "Soundtrack", "Atmospheric", "Difficult", "Replay Value", "Beautiful",
        "Funny", "Cute", "Relaxing", "Cozy", "Family Friendly", "Addictive", "Classic",
        "Masterpiece", "Moddable", "Controller", "3D", "2D", "2.5D", "First-Person",
        "Third Person", "Top-Down", "Isometric", "Realistic", "Stylized", "Colorful",
        "Pixel Graphics", "Story Rich", "Short", "Casual", "VR", "Choices Matter",
        "Multiple Endings", "Nudity", "Sexual Content", "Mature", "Violent", "Gore", "Blood",
        "Female Protagonist", "Cartoony", "Cartoon", "Comedy", "Dark Humor", "Dark",
        "Fast-Paced", "Old School", "Retro", "Nostalgia", "Hand-drawn", "Cinematic",
        "Minimalist", "Emotional", "Comic Book", "Benchmark", "Software", "Utilities", "Kids",
        "Non-fiction", "Drama", "Erotic", "Immersive", "Lore-Rich", "Epic",
        "Character Customization", "Inventory Management", "Physics", "Logic", "Score Attack",
        "Procedural Generation", "Mod", "Steam Workshop", "Remake", "Remaster", "Sequel",
        "Episodic", "1980s", "1990's",
        // Steam tags that are widely mis-applied or say nothing about the kind of game
        "Immersive Sim", "Tutorial", "Asynchronous Multiplayer", "Combat",
        "Artificial Intelligence", "Gambling",
    ]
    .iter()
    .map(|s| s.to_lowercase())
    .collect()
});

/// IGDB (via Playnite's IGDB plugin) names mapped onto the Steam tag vocabulary.
static ALIASES: LazyLock<HashMap<String, &'static str>> = LazyLock::new(|| {
    [
        ("Real Time Strategy (RTS)", "RTS"),
        ("Turn-based strategy (TBS)", "Turn-Based Strategy"),
        ("Role-playing (RPG)", "RPG"),
        ("Simulator", "Simulation"),
        ("Hack and slash/Beat 'em up", "Hack and Slash"),
        ("Point-and-click", "Point & Click"),
        ("Card & Board Game", "Card Game"),
        ("Quiz/Trivia", "Trivia"),
        ("Platform", "Platformer"),
        ("Sport", "Sports"),
        ("Science fiction", "Sci-fi"),
        ("Warfare", "War"),
        ("Open world", "Open World"),
        ("4X (explore, expand, exploit, and exterminate)", "4X"),
        ("Business", "Management"),
        ("Massively Multiplayer Online (MMO)", "Massively Multiplayer"),
    ]
    .into_iter()
    .map(|(k, v)| (k.to_lowercase(), v))
    .collect()
});

static TRAILING_PARENS: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\s*\([^)]*\)\s*$").unwrap());

pub fn canonical(name: &str) -> Option<String> {
    if name.trim().is_empty() {
        return None;
    }
    let name = name.trim();
    if let Some(alias) = ALIASES.get(&name.to_lowercase()) {
        return Some((*alias).to_string());
    }
    // "Something (ABBR)" -> "Something"
    Some(TRAILING_PARENS.replace(name, "").trim().to_string())
}

/// `ranked` is most relevant first (Steam tags are already vote-ordered; IGDB: genres then themes).
pub fn build<S: AsRef<str>>(ranked: &[S], max: usize) -> Vec<String> {
    let mut result = Vec::new();
    let mut seen = HashSet::new();
    for raw in ranked {
        let Some(name) = canonical(raw.as_ref()) else { continue };
        let key = name.to_lowercase();
        if name.is_empty() || NOT_DESCRIPTIVE.contains(&key) || !seen.insert(key) {
            continue;
        }
        result.push(name);
        if result.len() >= max {
            break;
        }
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn skips_filler_dedupes_and_limits() {
        let tags = ["Singleplayer", "World War II", "wargame", "Wargame", "Atmospheric", "Tanks", "RTS", "Strategy"];
        assert_eq!(build(&tags, 3), vec!["World War II", "wargame", "Tanks"]);
    }

    #[test]
    fn maps_igdb_names_and_strips_abbreviations() {
        assert_eq!(canonical("Real Time Strategy (RTS)").as_deref(), Some("RTS"));
        assert_eq!(canonical("Simulator").as_deref(), Some("Simulation"));
        assert_eq!(canonical("Tactical shooter (TS)").as_deref(), Some("Tactical shooter"));
        assert_eq!(canonical("  ").as_deref(), None);
    }
}
