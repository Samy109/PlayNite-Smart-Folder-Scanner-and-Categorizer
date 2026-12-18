//! Picks the Steam store entry that is really the same game, or nothing.

use crate::name_cleaner::ci;
use crate::name_tools;
use fancy_regex::Regex;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::sync::LazyLock;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SteamSearchHit {
    pub app_id: u32,
    pub name: String,
    pub kind: String,
}

impl SteamSearchHit {
    pub fn app(app_id: u32, name: &str) -> Self {
        SteamSearchHit { app_id, name: name.to_string(), kind: "app".into() }
    }
}

static NON_GAME: LazyLock<Regex> = LazyLock::new(|| {
    ci(r"\b(demo|soundtrack|ost|dlc|season pass|artbook|art book|playtest|dedicated server|sdk|editor|bundle|upgrade|pack)\b")
});

pub(crate) static PRE_RELEASE_SUFFIX: LazyLock<Regex> =
    LazyLock::new(|| ci(r"[\s\-:]+(playtest|closed beta|open beta|beta|alpha|early access)\s*$"));

static DIGITS: LazyLock<Regex> = LazyLock::new(|| Regex::new("[0-9]+").unwrap());
static EDITION: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new("(complete|definitive|goty|gameoftheyear|enhanced|remastered|deluxe|ultimate|anniversary)?edition$|remastered$|(complete)?(anthology|collection)$").unwrap()
});

pub const ACCEPT_THRESHOLD: f64 = 0.82;

fn matches(re: &Regex, text: &str) -> bool {
    re.is_match(text).unwrap_or(false)
}

/// Returns the best hit and its score; the hit is `None` when nothing reaches [`ACCEPT_THRESHOLD`].
pub fn pick_best<'a>(game_name: &str, hits: &'a [SteamSearchHit]) -> (Option<&'a SteamSearchHit>, f64) {
    // "ZERO Sievert 2 Playtest" is the playtest build of the store game "ZERO Sievert 2"
    let game_name = PRE_RELEASE_SUFFIX.replace(game_name, "").into_owned();
    let wanted = name_tools::normalize(&game_name);
    let wanted_is_non_game = matches(&NON_GAME, &game_name);
    let wanted_loose = loose(&game_name);
    let mut best: Option<&SteamSearchHit> = None;
    let mut best_score = 0.0_f64;

    // never match "X Demo" / "X Soundtrack" to the game X (unless the folder itself is a demo/playtest)
    let eligible: Vec<(&SteamSearchHit, usize)> = hits
        .iter()
        .enumerate()
        .map(|(i, h)| (h, i + 1))
        .filter(|(h, _)| {
            !h.name.trim().is_empty()
                && h.kind.eq_ignore_ascii_case("app")
                && (wanted_is_non_game || !matches(&NON_GAME, &h.name))
        })
        .collect();

    // How many results share each "Title" of a "Title: Subtitle" name. One means the subtitle is just this
    // game's full name; several ("Fallout: New Vegas", "Fallout: A Post Nuclear...") means a series.
    let mut colon_titles: HashMap<String, usize> = HashMap::new();
    for (h, _) in &eligible {
        if let Some(t) = colon_title(&h.name) {
            *colon_titles.entry(t).or_insert(0) += 1;
        }
    }

    for (h, rank) in eligible {
        let norm = name_tools::normalize(&h.name);

        // "Doom" is not "DOOM 64", "Sudden Strike 5" is not "Sudden Strike 4"
        if numbers(&norm) != numbers(&wanted) {
            continue;
        }

        let mut candidate_score;
        if norm == wanted {
            candidate_score = 1.0;
        } else {
            candidate_score =
                if strip(&norm) == strip(&wanted) { 0.95 } else { symmetric(&game_name, &h.name) };

            // "HackHub - Ultimate Hacker Simulator": the store name is the game name plus a " - " tagline.
            // Only " - " counts; "X: Something" is usually a sequel or spin-off.
            if let Some(dash) = h.name.find(" - ") {
                if dash > 0 && loose(&h.name[..dash]) == wanted_loose {
                    candidate_score = candidate_score.max(0.9);
                }
            }

            // only a plural/singular difference: "The Boss Gangsters" vs "The Boss Gangster"
            if loose(&h.name) == wanted_loose {
                candidate_score = candidate_score.max(0.95);
            }

            // "The Boss Gangster: Criminal Empire" for a folder called "The Boss Gangsters", but only when no
            // other result shares that title (otherwise it is a series and the subtitle picks the game)
            if let Some(title) = colon_title(&h.name) {
                if title == wanted_loose && colon_titles.get(&title) == Some(&1) {
                    candidate_score = candidate_score.max(0.86);
                }
            }
        }

        candidate_score -= 0.01 * (rank as f64 - 1.0); // Steam's own ordering is a tie-breaker

        if candidate_score > best_score {
            best_score = candidate_score;
            best = Some(h);
        }
    }

    (if best_score >= ACCEPT_THRESHOLD { best } else { None }, best_score)
}

/// Normalised name that ignores plural "s" endings ("gangsters" = "gangster", "boss" stays "boss").
pub fn loose(text: &str) -> String {
    name_tools::tokenize(text)
        .into_iter()
        .map(|t| {
            if t.len() > 3 && t.ends_with('s') && !t.ends_with("ss") {
                t[..t.len() - 1].to_string()
            } else {
                t
            }
        })
        .collect()
}

fn colon_title(store_name: &str) -> Option<String> {
    store_name.find(':').filter(|&i| i > 0).map(|i| loose(&store_name[..i]))
}

fn symmetric(a: &str, b: &str) -> f64 {
    // Both directions must agree, otherwise "Doom" would match "Doom Eternal".
    name_tools::similarity_with(a, b, false).min(name_tools::similarity_with(b, a, false))
}

fn numbers(normalized: &str) -> String {
    DIGITS
        .find_iter(normalized)
        .flatten()
        .map(|m| m.as_str().trim_start_matches('0').to_string())
        .collect::<Vec<_>>()
        .join(",")
}

fn strip(normalized: &str) -> String {
    // Edition suffixes that commonly differ between a folder name and the store name
    // "Blitzkrieg" is sold on Steam as "Blitzkrieg Anthology" (the game plus its expansions)
    EDITION.replace(normalized, "").into_owned()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn hits(names: &[&str]) -> Vec<SteamSearchHit> {
        names.iter().enumerate().map(|(i, n)| SteamSearchHit::app(i as u32 + 1, n)).collect()
    }

    fn pick(game: &str, names: &[&str]) -> Option<String> {
        let h = hits(names);
        pick_best(game, &h).0.map(|x| x.name.clone())
    }

    #[test]
    fn exact_match_wins_over_sequels() {
        assert_eq!(pick("Doom", &["DOOM Eternal", "DOOM 64", "DOOM"]).as_deref(), Some("DOOM"));
        assert_eq!(pick("Sudden Strike 5", &["Sudden Strike 4"]), None);
    }

    #[test]
    fn never_matches_demos_soundtracks_or_dlc() {
        assert_eq!(pick("Half Sword", &["Half Sword Demo", "Half Sword Soundtrack"]), None);
        assert_eq!(
            pick("Half Sword", &["Half Sword Demo", "Half Sword"]).as_deref(),
            Some("Half Sword")
        );
    }

    #[test]
    fn plural_and_edition_differences_are_tolerated() {
        assert_eq!(
            pick("The Boss Gangsters", &["The Boss Gangster"]).as_deref(),
            Some("The Boss Gangster")
        );
        assert_eq!(
            pick("Blitzkrieg", &["Blitzkrieg Anthology"]).as_deref(),
            Some("Blitzkrieg Anthology")
        );
    }

    #[test]
    fn dash_taglines_and_unique_colon_subtitles_match() {
        assert_eq!(
            pick("HackHub", &["HackHub - Ultimate Hacker Simulator"]).as_deref(),
            Some("HackHub - Ultimate Hacker Simulator")
        );
        assert_eq!(
            pick("The Boss Gangsters", &["The Boss Gangster: Criminal Empire"]).as_deref(),
            Some("The Boss Gangster: Criminal Empire")
        );
        // a series: two results share the "Fallout" title, so the bare name must not pick either
        assert_eq!(pick("Fallout", &["Fallout: New Vegas", "Fallout: A Post Nuclear Role Playing Game"]), None);
    }

    #[test]
    fn playtest_folder_matches_the_store_game() {
        assert_eq!(
            pick("ZERO Sievert 2 Playtest", &["ZERO Sievert 2"]).as_deref(),
            Some("ZERO Sievert 2")
        );
    }

    #[test]
    fn unrelated_results_are_rejected() {
        assert_eq!(pick("Half Sword", &["Counter-Strike 2", "Sword Art"]), None);
    }
}
