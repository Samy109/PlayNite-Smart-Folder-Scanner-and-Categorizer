//! Turns a game folder name into a display name. The folder name is the source of truth; this only strips
//! release-group / repack / version noise that people (and download tools) bolt onto folder names.

use fancy_regex::Regex;
use std::sync::LazyLock;

const REPACKERS: &[&str] = &[
    "igruha", "fitgirl", "fit girl", "dodi", "xatab", "elamigos", "kaos", "chovka", "decepticon",
    "r.g. mechanics", "mechanics", "r.g mechanics", "gnarly", "tinyrepacks", "masquerade",
    "darcktmz", "corepack", "elamigos",
];

const SCENE_GROUPS: &[&str] = &[
    "codex", "skidrow", "plaza", "rune", "tenoke", "flt", "fairlight", "doge", "empress",
    "razor1911", "razor", "goldberg", "hoodlum", "cpy", "reloaded", "prophet", "darksiders",
    "tinyiso", "simplex", "p2p", "elamigos", "gog", "steamrip", "repack", "portable",
    "multi\\d+", "x64", "x86", "win64", "win32",
];

pub(crate) fn ci(pattern: &str) -> Regex {
    // Inline flag: the builder's case_insensitive switch is not honoured for every pattern shape.
    Regex::new(&format!("(?i:{pattern})")).unwrap_or_else(|e| panic!("bad regex {pattern:?}: {e}"))
}

fn escaped_repackers() -> String {
    REPACKERS
        .iter()
        .map(|r| fancy_regex::escape(r).into_owned())
        .collect::<Vec<_>>()
        .join("|")
}

static SEPARATORS: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"[._]").unwrap());
static SEPARATOR_TO_SPACE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?<=\D)[._]|[._](?=\D)").unwrap());
static BRACKET_TAGS: LazyLock<Regex> = LazyLock::new(|| ci(r"\[[^\]]*\]|\{[^}]*\}"));
static PAREN_TAGS: LazyLock<Regex> = LazyLock::new(|| {
    ci(&format!(
        r"\((?=[^)]*(repack|gog|steam|rip|v\d|build|update|multi|portable|edition by|by |{}|\d{{4}}))[^)]*\)",
        escaped_repackers()
    ))
});
static BY_REPACKER: LazyLock<Regex> = LazyLock::new(|| {
    ci(&format!(r"[\s\-]+(by\s+)?({})(\s+repack)?\s*$", escaped_repackers()))
});
static VERSION: LazyLock<Regex> = LazyLock::new(|| {
    ci(r"[\s\-]+(v|ver\.?|version\s*)\d+([._]\d+)*[a-z]?(\s*(hotfix|fix|patch)\s*\d*)?\s*$")
});
static BUILD: LazyLock<Regex> = LazyLock::new(|| ci(r"[\s\-]+(build|b)\s*\.?\s*\d{3,}\s*$"));
static DOTTED_VERSION: LazyLock<Regex> =
    LazyLock::new(|| ci(r"[\s\-]+\d+\.\d+(\.\d+)*[a-z]?\s*$"));
static SCENE: LazyLock<Regex> =
    LazyLock::new(|| ci(&format!(r"[\s\-.]+({})\s*$", SCENE_GROUPS.join("|"))));
static MULTI_SPACE: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\s{2,}").unwrap());

fn replace_all(re: &Regex, text: &str, with: &str) -> String {
    re.replace_all(text, with).into_owned()
}

pub fn clean(folder_name: &str) -> String {
    if folder_name.trim().is_empty() {
        return folder_name.to_string();
    }

    let mut name = folder_name.trim().to_string();

    // dots/underscores used as spaces ("Road.to.Vostok", "Half_Sword") - only when there are no real spaces
    if !name.contains(' ') && SEPARATORS.is_match(&name).unwrap_or(false) {
        name = replace_all(&SEPARATOR_TO_SPACE, &name, " ");
    } else {
        name = name.replace('_', " ");
    }

    // [anything] and {anything} are always tags
    name = replace_all(&BRACKET_TAGS, &name, " ");

    // (tags) only when they look like release info or a year; other parentheses (real subtitles) are kept
    name = replace_all(&PAREN_TAGS, &name, " ");

    // " by Igruha", " - FitGirl Repack"
    name = replace_all(&BY_REPACKER, &name, "");

    // trailing version / build numbers: "v1.2.3", "Build 12345", "1.0.4b", "Early Access 0.3"
    for _ in 0..3 {
        let before = name.clone();
        name = replace_all(&VERSION, &name, "");
        name = replace_all(&BUILD, &name, "");
        name = replace_all(&DOTTED_VERSION, &name, "");

        // trailing scene/store tags: "-CODEX", " GOG", ".Repack"
        name = replace_all(&SCENE, &name, "");
        if name == before {
            break;
        }
    }

    name = replace_all(&MULTI_SPACE, &name, " ");
    let name = name.trim_matches(|c: char| matches!(c, ' ' | '-' | '.' | ',')).to_string();

    // never "clean" a name into nothing
    if name.trim().is_empty() {
        folder_name.trim().to_string()
    } else {
        name
    }
}

#[cfg(test)]
mod tests {
    use super::clean;

    #[test]
    fn strips_repack_and_version_noise() {
        assert_eq!(clean("Road.to.Vostok"), "Road to Vostok");
        assert_eq!(clean("Half_Sword"), "Half Sword");
        assert_eq!(clean("Cyberpunk 2077 [FitGirl Repack]"), "Cyberpunk 2077");
        assert_eq!(clean("Some Game v1.2.3"), "Some Game");
        assert_eq!(clean("Some Game - CODEX"), "Some Game");
        assert_eq!(clean("Some Game by Igruha"), "Some Game");
        assert_eq!(clean("Some Game (v1.0.4)"), "Some Game");
        assert_eq!(clean("Game (Special Subtitle)"), "Game (Special Subtitle)");
    }

    #[test]
    fn never_cleans_to_nothing() {
        assert_eq!(clean("[FitGirl]"), "[FitGirl]");
    }

    #[test]
    fn keeps_numbers_that_are_part_of_the_name() {
        assert_eq!(clean("Fallout 4"), "Fallout 4");
        assert_eq!(clean("Cyberpunk.2077"), "Cyberpunk 2077");
    }
}
