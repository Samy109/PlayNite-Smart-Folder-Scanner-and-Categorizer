//! Name normalisation, tokenising and fuzzy comparison between a game folder name
//! and an executable / product name.

use fancy_regex::Regex;
use std::collections::{HashMap, HashSet};
use std::sync::LazyLock;
use unicode_normalization::{char::is_combining_mark, UnicodeNormalization};

static ROMAN: LazyLock<HashMap<&'static str, &'static str>> = LazyLock::new(|| {
    HashMap::from([
        ("i", "1"),
        ("ii", "2"),
        ("iii", "3"),
        ("iv", "4"),
        ("v", "5"),
        ("vi", "6"),
        ("vii", "7"),
        ("viii", "8"),
        ("ix", "9"),
        ("x", "10"),
        ("xi", "11"),
        ("xii", "12"),
        ("xiii", "13"),
        ("xiv", "14"),
        ("xv", "15"),
    ])
});

static STOP_WORDS: LazyLock<HashSet<&'static str>> =
    LazyLock::new(|| HashSet::from(["the", "of", "a", "an", "and", "to", "in", "on", "for"]));

/// Tokens that appear in executable names but say nothing about which game it is.
static EXE_NOISE_TOKENS: LazyLock<HashSet<&'static str>> = LazyLock::new(|| {
    HashSet::from([
        "win", "win32", "win64", "x64", "x86", "64", "32", "86", "shipping", "bit", "64bit",
        "32bit", "dx9", "dx10", "dx11", "dx12", "d3d9", "d3d11", "d3d12", "vulkan", "vk",
        "opengl", "gl", "steam", "gog", "epic", "eos", "egs", "retail", "release", "final",
        "client", "exe", "x",
    ])
});

static CHUNK: LazyLock<Regex> = LazyLock::new(|| Regex::new("[A-Za-z0-9]+").unwrap());
static PARTS: LazyLock<Regex> =
    LazyLock::new(|| Regex::new("[A-Z]+(?=[A-Z][a-z])|[A-Z]?[a-z]+|[A-Z]+|[0-9]+").unwrap());

/// Splits on punctuation, camelCase and letter/digit boundaries; lower-cases; roman numerals become digits.
pub fn tokenize(text: &str) -> Vec<String> {
    tokenize_with(text, true)
}

pub fn tokenize_with(text: &str, convert_roman: bool) -> Vec<String> {
    let mut tokens = Vec::new();
    if text.trim().is_empty() {
        return tokens;
    }

    let text = remove_diacritics(text).replace(['\'', '\u{2019}'], "");
    for chunk in CHUNK.find_iter(&text).flatten() {
        let chunk = chunk.as_str();
        for p in PARTS.find_iter(chunk).flatten() {
            let value = p.as_str();
            let mut t = value.to_lowercase();

            // A roman numeral is only trusted when it stands alone ("Diablo III", "Schedule I") or is an
            // upper-case run inside a word ("DiabloIII64"). "x64" or "FoV2" must not turn into numbers.
            let standalone = value.len() == chunk.len();
            let upper_run = value.chars().count() >= 2 && value.chars().all(|c| c.is_uppercase());
            if convert_roman && (standalone || upper_run) {
                if let Some(d) = ROMAN.get(t.as_str()) {
                    t = (*d).to_string();
                }
            }
            tokens.push(t);
        }
    }
    tokens
}

/// Lower-case alphanumeric-only form used for strict equality checks.
pub fn normalize(text: &str) -> String {
    tokenize(text).concat()
}

pub fn remove_diacritics(text: &str) -> String {
    text.nfd().filter(|c| !is_combining_mark(*c)).nfc().collect()
}

fn acronym<'a>(tokens: impl IntoIterator<Item = &'a String>) -> String {
    let mut s = String::new();
    for t in tokens {
        let Some(first) = t.chars().next() else { continue };
        if first.is_ascii_digit() {
            s.push_str(t);
        } else {
            s.push(first);
        }
    }
    s
}

/// How strongly does `candidate` (an exe stem, product name...) refer to the game called `game_name`?
/// 0 = unrelated, 1 = identical.
pub fn similarity(game_name: &str, candidate: &str) -> f64 {
    similarity_with(game_name, candidate, true)
}

pub fn similarity_with(game_name: &str, candidate: &str, ignore_exe_noise: bool) -> f64 {
    let game_tokens = tokenize(game_name);
    let raw_cand_tokens = tokenize(candidate);
    if game_tokens.is_empty() || raw_cand_tokens.is_empty() {
        return 0.0;
    }

    let game_set: HashSet<&str> = game_tokens.iter().map(String::as_str).collect();
    let cand_tokens: Vec<String> = if ignore_exe_noise {
        raw_cand_tokens
            .into_iter()
            .filter(|t| !EXE_NOISE_TOKENS.contains(t.as_str()) || game_set.contains(t.as_str()))
            .collect()
    } else {
        raw_cand_tokens
    };
    if cand_tokens.is_empty() {
        return 0.0;
    }

    let g = game_tokens.concat();
    let c = cand_tokens.concat();
    let mut best = 0.0_f64;

    // 1. identical once punctuation / case / numerals are normalised
    if g == c {
        return 1.0;
    }

    // 2. one contains the other ("CasinoEmpire" in "Hoyle Casino Empire", "Deadzone" in "Deadzone Rogue")
    let (shorter, longer) = if g.len() < c.len() { (&g, &c) } else { (&c, &g) };
    if shorter.len() >= 4 && longer.contains(shorter.as_str()) {
        let ratio = shorter.len() as f64 / longer.len() as f64;
        let base = if longer.starts_with(shorter.as_str()) { 0.62 } else { 0.55 };
        best = best.max(base + 0.35 * ratio);
    }

    // 3. acronyms: "TS4" = The Sims 4, "RTV" = Road to Vostok, "wic" = World in Conflict (Complete Edition)
    let mut acronyms: Vec<String> = Vec::new();
    for a in [
        acronym(&game_tokens),
        acronym(game_tokens.iter().filter(|t| !STOP_WORDS.contains(t.as_str()))),
    ] {
        if a.chars().count() >= 2 && !acronyms.contains(&a) {
            acronyms.push(a);
        }
    }

    for acr in &acronyms {
        if &c == acr {
            best = best.max(0.88);
        } else if c.chars().count() >= 2 && acr.starts_with(c.as_str()) {
            best = best.max(0.6 + 0.25 * c.len() as f64 / acr.len() as f64);
        }

        // first exe token is the acronym and the rest are generic ("AFFGame", "TS4_x64")
        if cand_tokens.len() > 1 && cand_tokens[0].chars().count() >= 2 && &cand_tokens[0] == acr {
            best = best.max(0.75);
        }
    }

    // 4. token coverage, where a candidate token may also be the acronym of a run of game tokens ("SupremeRulerCW")
    let mut matched = 0usize;
    let mut covered_game: HashSet<usize> = HashSet::new();
    for ct in &cand_tokens {
        let mut hit = false;
        for (i, gt) in game_tokens.iter().enumerate() {
            if gt == ct
                || (ct.len() >= 4 && gt.starts_with(ct.as_str()))
                || (gt.len() >= 4 && ct.starts_with(gt.as_str()))
            {
                hit = true;
                covered_game.insert(i);
                break;
            }
        }

        let ct_len = ct.chars().count();
        if !hit && ct_len >= 2 && ct.chars().all(char::is_alphabetic) {
            let mut i = 0;
            while i + ct_len <= game_tokens.len() && !hit {
                if &acronym(&game_tokens[i..i + ct_len]) == ct {
                    hit = true;
                    for k in 0..ct_len {
                        covered_game.insert(i + k);
                    }
                }
                i += 1;
            }
        }

        if hit {
            matched += 1;
        }
    }

    if matched > 0 {
        let cand_coverage = matched as f64 / cand_tokens.len() as f64;
        let significant: Vec<usize> = game_tokens
            .iter()
            .enumerate()
            .filter(|(_, t)| !STOP_WORDS.contains(t.as_str()))
            .map(|(i, _)| i)
            .collect();
        let game_coverage = if significant.is_empty() {
            0.0
        } else {
            significant.iter().filter(|i| covered_game.contains(i)).count() as f64
                / significant.len() as f64
        };
        best = best.max(0.5 * cand_coverage + 0.45 * game_coverage);
    }

    // 5. character bigram similarity as a fallback for near-misses ("openrct2" vs "openrc2")
    best = best.max(0.9 * dice(&g, &c));

    best.min(0.99)
}

fn dice(a: &str, b: &str) -> f64 {
    let a: Vec<char> = a.chars().collect();
    let b: Vec<char> = b.chars().collect();
    if a.len() < 2 || b.len() < 2 {
        return 0.0;
    }

    let mut bigrams: HashMap<(char, char), i32> = HashMap::new();
    for w in a.windows(2) {
        *bigrams.entry((w[0], w[1])).or_insert(0) += 1;
    }

    let mut hits = 0;
    for w in b.windows(2) {
        if let Some(n) = bigrams.get_mut(&(w[0], w[1])) {
            if *n > 0 {
                hits += 1;
                *n -= 1;
            }
        }
    }

    2.0 * hits as f64 / ((a.len() - 1 + b.len() - 1) as f64)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tokenizes_camel_case_and_roman() {
        assert_eq!(tokenize("DiabloIII64"), vec!["diablo", "3", "64"]);
        assert_eq!(tokenize("Diablo III"), vec!["diablo", "3"]);
        assert_eq!(tokenize("x64"), vec!["x", "64"]);
        assert_eq!(tokenize("Clive Barker's Undying"), vec!["clive", "barkers", "undying"]);
        assert_eq!(normalize("Pokémon"), "pokemon");
    }

    #[test]
    fn acronyms_match() {
        assert!(similarity("The Sims 4", "TS4_x64") > 0.7);
        assert!(similarity("Road to Vostok", "RTV") >= 0.88);
        assert!(similarity("Supreme Ruler Cold War", "SupremeRulerCW") > 0.5);
    }

    #[test]
    fn identical_is_one_and_unrelated_is_low() {
        assert_eq!(similarity("Half Sword", "Half_Sword"), 1.0);
        assert!(similarity("Half Sword", "UnityCrashHandler64") < 0.4);
    }
}
