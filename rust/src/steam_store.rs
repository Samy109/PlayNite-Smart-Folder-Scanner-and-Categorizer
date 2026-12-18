//! Keyless Steam store lookups: store search for the app id, IStoreBrowseService/GetItems for the
//! (hashed) library artwork URLs, appdetails for genres. All calls are blocking; callers run on a
//! background thread.

use crate::name_cleaner::ci;
use crate::steam_matcher::{self, SteamSearchHit};
use fancy_regex::Regex;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::HashMap;
use std::sync::{LazyLock, Mutex};
use std::time::Duration;

const ASSET_BASE: &str = "https://shared.cloudflare.steamstatic.com/store_item_assets/";

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct SteamAppInfo {
    pub app_id: u32,
    pub name: String,
    pub cover_url: Option<String>,
    pub background_url: Option<String>,
    pub icon_url: Option<String>,
    pub short_description: Option<String>,
    pub developers: Vec<String>,
    pub publishers: Vec<String>,
    pub genres: Vec<String>,
    /// Steam user tags, most-voted first ("Base Building", "Colony Sim", "World War II"...).
    pub tags: Vec<String>,
    /// Unix seconds of the Steam release date.
    pub release_date: Option<i64>,
}

impl SteamAppInfo {
    pub fn store_url(&self) -> String {
        format!("https://store.steampowered.com/app/{}/", self.app_id)
    }
}

/// Steam user-tag ids whose names are Steam's official genre names.
const GENRE_TAGS: &[(u64, &str)] = &[
    (19, "Action"),
    (21, "Adventure"),
    (597, "Casual"),
    (492, "Indie"),
    (128, "Massively Multiplayer"),
    (699, "Racing"),
    (122, "RPG"),
    (599, "Simulation"),
    (701, "Sports"),
    (9, "Strategy"),
    (493, "Early Access"),
    (113, "Free To Play"),
];

static TAG_NAMES: Mutex<Option<HashMap<u64, String>>> = Mutex::new(None);

static EDITION_SUFFIX: LazyLock<Regex> = LazyLock::new(|| {
    ci(r"\s*[-:]\s*(complete|definitive|goty|game of the year|enhanced|deluxe|ultimate)\s+edition\s*$")
});
static PUNCT: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"[^\w\s]").unwrap());
static SPACES: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\s+").unwrap());
static PLURAL: LazyLock<Regex> = LazyLock::new(|| ci(r"\b(\w{4,}?[^s\W])s\b"));

pub struct SteamStore {
    agent: ureq::Agent,
}

impl Default for SteamStore {
    fn default() -> Self {
        Self::new()
    }
}

impl SteamStore {
    pub fn new() -> Self {
        let agent = ureq::AgentBuilder::new()
            .timeout(Duration::from_secs(20))
            .user_agent("SmartFolderScanner/2.0 (Rust)")
            .build();
        SteamStore { agent }
    }

    /// Finds the Steam app that is the same game as `game_name`, or `None`. The second value is the best match score.
    pub fn find(&self, game_name: &str) -> (Option<SteamAppInfo>, f64) {
        let mut match_score = 0.0_f64;
        for term in search_terms(game_name) {
            let hits = self.search(&term);
            let (hit, score) = steam_matcher::pick_best(game_name, &hits);
            match_score = match_score.max(score);
            if let Some(hit) = hit {
                let info = self.get_app(hit.app_id).unwrap_or_else(|| SteamAppInfo {
                    app_id: hit.app_id,
                    name: hit.name.clone(),
                    ..Default::default()
                });
                return (Some(info), score);
            }
        }
        (None, match_score)
    }

    pub fn search(&self, term: &str) -> Vec<SteamSearchHit> {
        let url = format!(
            "https://store.steampowered.com/api/storesearch/?l=english&cc=US&term={}",
            urlencode(term)
        );
        let Some(json) = self.get_json(&url) else { return Vec::new() };
        parse_search(&json)
    }

    pub fn get_app(&self, app_id: u32) -> Option<SteamAppInfo> {
        let input = format!(
            "{{\"ids\":[{{\"appid\":{app_id}}}],\"context\":{{\"language\":\"english\",\"country_code\":\"US\"}},\"data_request\":{{\"include_assets\":true,\"include_basic_info\":true,\"include_release\":true,\"include_tag_count\":20}}}}"
        );
        let url = format!(
            "https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json={}",
            urlencode(&input)
        );
        let json = self.get_json(&url)?;
        let mut info = parse_store_item(&json, app_id)?;

        let genres_url = format!(
            "https://store.steampowered.com/api/appdetails?l=english&appids={app_id}&filters=genres"
        );
        if let Some(details) = self.get_json(&genres_url) {
            let genres = parse_genres(&details, app_id);
            if !genres.is_empty() {
                info.genres = genres;
            }
        }

        // Some games list no official genres. Steam's genre names also exist as user tags, so fall back to
        // those tags; other tags ("Farming Sim", "Mechs") are not genres and are ignored.
        let tag_ids = store_item(&json).and_then(|i| i.get("tagids")).and_then(Value::as_array);
        if let Some(ids) = tag_ids {
            let ids: Vec<u64> = ids.iter().filter_map(Value::as_u64).collect();
            let names = self.tag_names();
            info.tags = ids.iter().filter_map(|id| names.get(id).cloned()).collect();
            if info.genres.is_empty() {
                let mut genres: Vec<String> = Vec::new();
                for id in &ids {
                    if let Some((_, g)) = GENRE_TAGS.iter().find(|(t, _)| t == id) {
                        if !genres.iter().any(|x| x == g) {
                            genres.push((*g).to_string());
                        }
                    }
                }
                info.genres = genres;
            }
        }

        Some(info)
    }

    /// Steam's tag id -> English name list (about 450 tags), fetched once per process.
    fn tag_names(&self) -> HashMap<u64, String> {
        let mut guard = TAG_NAMES.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(map) = guard.as_ref() {
            return map.clone();
        }
        let map = self
            .get_json("https://api.steampowered.com/IStoreService/GetTagList/v1/?language=english")
            .map(|j| parse_tag_list(&j))
            .unwrap_or_default();
        if !map.is_empty() {
            *guard = Some(map.clone()); // only cache a good answer, retry next time otherwise
        }
        map
    }

    /// Downloads a URL to a file; returns false on any failure.
    pub fn download(&self, url: &str, target: &std::path::Path) -> bool {
        let Some(bytes) = self.send(url) else { return false };
        if bytes.is_empty() {
            return false;
        }
        if let Some(parent) = target.parent() {
            let _ = std::fs::create_dir_all(parent);
        }
        std::fs::write(target, bytes).is_ok()
    }

    fn get_json(&self, url: &str) -> Option<Value> {
        let body = self.send(url)?;
        if body.iter().all(u8::is_ascii_whitespace) {
            return None;
        }
        serde_json::from_slice(&body).ok()
    }

    fn send(&self, url: &str) -> Option<Vec<u8>> {
        for attempt in 0..3u64 {
            match self.agent.get(url).call() {
                Ok(resp) => {
                    let mut buf = Vec::new();
                    std::io::Read::read_to_end(&mut resp.into_reader(), &mut buf).ok()?;
                    return Some(buf);
                }
                Err(ureq::Error::Status(code, _)) if code == 429 || code >= 500 => {
                    std::thread::sleep(Duration::from_millis(1500 * (attempt + 1)));
                }
                Err(_) => return None,
            }
        }
        None
    }
}

fn urlencode(s: &str) -> String {
    percent_encoding::utf8_percent_encode(s, percent_encoding::NON_ALPHANUMERIC).to_string()
}

pub fn search_terms(game_name: &str) -> Vec<String> {
    let mut terms = vec![game_name.to_string()];

    // Steam search is literal-ish: "Clive Barkers" will not always find "Clive Barker's", so also try without
    // edition suffixes / punctuation.
    let simpler = EDITION_SUFFIX.replace(game_name, "").into_owned();
    let simpler = PUNCT.replace_all(&simpler, " ").into_owned();
    let simpler = SPACES.replace_all(&simpler, " ").trim().to_string();
    if !simpler.eq_ignore_ascii_case(game_name) {
        terms.push(simpler.clone());
    }

    let released = steam_matcher::PRE_RELEASE_SUFFIX.replace(game_name, "").into_owned();
    if !released.eq_ignore_ascii_case(game_name) && !released.eq_ignore_ascii_case(&simpler) {
        terms.push(released.clone());
    }

    // Steam search does not stem: "The Boss Gangsters" finds nothing, "The Boss Gangster" finds the game
    let singular = PLURAL.replace_all(&released, "$1").into_owned();
    if !singular.eq_ignore_ascii_case(&released) && !singular.eq_ignore_ascii_case(game_name) {
        terms.push(singular);
    }
    terms
}

// ------------------------------------------------------------------ response parsing (pure, unit-tested)

pub fn parse_search(json: &Value) -> Vec<SteamSearchHit> {
    json.get("items")
        .and_then(Value::as_array)
        .map(|items| {
            items
                .iter()
                .filter_map(|i| {
                    Some(SteamSearchHit {
                        app_id: i.get("id")?.as_u64()? as u32,
                        name: i.get("name")?.as_str()?.to_string(),
                        kind: i.get("type").and_then(Value::as_str).unwrap_or("app").to_string(),
                    })
                })
                .collect()
        })
        .unwrap_or_default()
}

fn store_item(json: &Value) -> Option<&Value> {
    json.get("response")?.get("store_items")?.as_array()?.first()
}

fn parse_tag_list(json: &Value) -> HashMap<u64, String> {
    let mut map = HashMap::new();
    let tags = json.get("response").and_then(|r| r.get("tags")).and_then(Value::as_array);
    for t in tags.into_iter().flatten() {
        let (Some(id), Some(name)) = (
            t.get("tagid").and_then(Value::as_u64),
            t.get("name").and_then(Value::as_str).filter(|n| !n.trim().is_empty()),
        ) else {
            continue;
        };
        map.entry(id).or_insert_with(|| name.to_string());
    }
    map
}

fn parse_genres(details: &Value, app_id: u32) -> Vec<String> {
    details
        .get(app_id.to_string())
        .and_then(|d| d.get("data"))
        .and_then(|d| d.get("genres"))
        .and_then(Value::as_array)
        .map(|g| {
            g.iter()
                .filter_map(|x| x.get("description").and_then(Value::as_str))
                .filter(|s| !s.trim().is_empty())
                .map(str::to_string)
                .collect()
        })
        .unwrap_or_default()
}

fn names_of(v: Option<&Value>) -> Vec<String> {
    v.and_then(Value::as_array)
        .map(|a| {
            a.iter()
                .filter_map(|e| e.get("name").and_then(Value::as_str))
                .filter(|n| !n.trim().is_empty())
                .map(str::to_string)
                .collect()
        })
        .unwrap_or_default()
}

pub fn parse_store_item(json: &Value, app_id: u32) -> Option<SteamAppInfo> {
    let item = store_item(json)?;
    if item.get("success").and_then(Value::as_i64) != Some(1) {
        return None;
    }

    let mut info = SteamAppInfo {
        app_id,
        name: item.get("name").and_then(Value::as_str).unwrap_or_default().to_string(),
        ..Default::default()
    };

    if let Some(a) = item.get("assets") {
        let s = |k: &str| a.get(k).and_then(Value::as_str).filter(|v| !v.is_empty());
        if let Some(format) = s("asset_url_format") {
            let url = |file: Option<&str>| file.map(|f| format!("{ASSET_BASE}{}", format.replace("${FILENAME}", f)));
            info.cover_url = url(s("library_capsule_2x")).or_else(|| url(s("library_capsule")));
            info.background_url = url(s("library_hero_2x"))
                .or_else(|| url(s("library_hero")))
                .or_else(|| url(s("raw_page_background")));
            if let Some(icon) = s("community_icon") {
                info.icon_url = Some(format!(
                    "https://cdn.cloudflare.steamstatic.com/steamcommunity/public/images/apps/{app_id}/{icon}.jpg"
                ));
            }
        }
    }

    if let Some(b) = item.get("basic_info") {
        info.short_description = b.get("short_description").and_then(Value::as_str).map(str::to_string);
        info.developers = names_of(b.get("developers"));
        info.publishers = names_of(b.get("publishers"));
    }

    info.release_date = item
        .get("release")
        .and_then(|r| r.get("steam_release_date"))
        .and_then(Value::as_i64)
        .filter(|&d| d > 0);

    Some(info)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn search_terms_cover_editions_plural_and_playtest() {
        assert_eq!(search_terms("Half Sword"), vec!["Half Sword"]);
        let t = search_terms("Clive Barker's Undying - Complete Edition");
        assert_eq!(t[0], "Clive Barker's Undying - Complete Edition");
        assert!(t.contains(&"Clive Barker s Undying".to_string()));
        assert!(search_terms("The Boss Gangsters").contains(&"The Boss Gangster".to_string()));
        let t = search_terms("ZERO Sievert 2 Playtest");
        assert!(t.contains(&"ZERO Sievert 2".to_string()));
    }

    #[test]
    fn parses_search_results() {
        let j = json!({"items": [{"id": 10, "name": "A", "type": "app"}, {"id": 11, "name": "B"}, {"name": "no id"}]});
        let hits = parse_search(&j);
        assert_eq!(hits.len(), 2);
        assert_eq!(hits[1].kind, "app");
    }

    #[test]
    fn parses_store_item_assets_and_metadata() {
        let j = json!({"response": {"store_items": [{
            "success": 1, "name": "Cool Game", "tagids": [19, 9],
            "assets": {
                "asset_url_format": "steam/apps/5/${FILENAME}?t=1",
                "library_capsule": "cap.jpg", "library_capsule_2x": "cap_2x.jpg",
                "library_hero": "hero.jpg", "community_icon": "abc"
            },
            "basic_info": {
                "short_description": "Short",
                "developers": [{"name": "Dev"}, {"name": " "}],
                "publishers": [{"name": "Pub"}]
            },
            "release": {"steam_release_date": 1700000000}
        }]}});
        let info = parse_store_item(&j, 5).unwrap();
        assert_eq!(info.name, "Cool Game");
        assert_eq!(
            info.cover_url.as_deref(),
            Some("https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps/5/cap_2x.jpg?t=1")
        );
        assert!(info.background_url.unwrap().ends_with("hero.jpg?t=1"));
        assert_eq!(
            info.icon_url.as_deref(),
            Some("https://cdn.cloudflare.steamstatic.com/steamcommunity/public/images/apps/5/abc.jpg")
        );
        assert_eq!(info.developers, vec!["Dev"]);
        assert_eq!(info.publishers, vec!["Pub"]);
        assert_eq!(info.release_date, Some(1_700_000_000));
    }

    #[test]
    fn failed_store_item_is_none() {
        let j = json!({"response": {"store_items": [{"success": 2}]}});
        assert!(parse_store_item(&j, 5).is_none());
        assert!(parse_store_item(&json!({}), 5).is_none());
    }

    #[test]
    fn parses_tags_and_genres() {
        let tags = parse_tag_list(&json!({"response": {"tags": [
            {"tagid": 9, "name": "Strategy"}, {"tagid": 9, "name": "Dup"}, {"tagid": 1, "name": ""}]}}));
        assert_eq!(tags.len(), 1);
        assert_eq!(tags[&9], "Strategy");

        let g = parse_genres(&json!({"5": {"success": true, "data": {"genres": [{"description": "Action"}, {"description": ""}]}}}), 5);
        assert_eq!(g, vec!["Action"]);
    }
}
