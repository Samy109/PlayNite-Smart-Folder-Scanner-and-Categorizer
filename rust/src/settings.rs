//! Persistent settings for the standalone app. Field names mirror the Playnite extension's settings.

use serde::{Deserialize, Serialize};
use std::path::PathBuf;

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(default)]
pub struct Settings {
    /// Library roots. Every immediate sub-folder of a root is one game.
    pub scan_folders: Vec<String>,
    /// Comma-separated folder names to skip.
    pub ignored_folders: String,
    /// Comma-separated categories given to every game.
    pub categories: String,
    pub download_steam_artwork: bool,
    pub import_steam_metadata: bool,
    /// Off by default: the folder name is the game name.
    pub use_steam_name: bool,
    pub descriptive_categories: bool,
    pub max_categories: usize,
    pub unblock_files: bool,
    pub max_scan_depth: usize,
    /// Where downloaded artwork is stored.
    pub artwork_folder: String,
}

impl Default for Settings {
    fn default() -> Self {
        Settings {
            scan_folders: Vec::new(),
            ignored_folders: String::new(),
            categories: String::new(),
            download_steam_artwork: true,
            import_steam_metadata: true,
            use_steam_name: false,
            descriptive_categories: true,
            max_categories: 6,
            unblock_files: true,
            max_scan_depth: 6,
            artwork_folder: String::new(),
        }
    }
}

pub fn split_list(text: &str) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    for s in text.split([',', ';']).map(str::trim).filter(|s| !s.is_empty()) {
        if !out.iter().any(|o| o.eq_ignore_ascii_case(s)) {
            out.push(s.to_string());
        }
    }
    out
}

impl Settings {
    pub fn path() -> PathBuf {
        let base = std::env::var_os("APPDATA")
            .or_else(|| std::env::var_os("XDG_CONFIG_HOME"))
            .map(PathBuf::from)
            .unwrap_or_else(|| PathBuf::from("."));
        base.join("SmartFolderScanner").join("settings.json")
    }

    pub fn load() -> Settings {
        Self::load_from(&Self::path())
    }

    pub fn load_from(path: &std::path::Path) -> Settings {
        std::fs::read(path).ok().and_then(|b| serde_json::from_slice(&b).ok()).unwrap_or_default()
    }

    pub fn save(&self) -> std::io::Result<()> {
        self.save_to(&Self::path())
    }

    pub fn save_to(&self, path: &std::path::Path) -> std::io::Result<()> {
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        std::fs::write(path, serde_json::to_vec_pretty(self).map_err(std::io::Error::other)?)
    }

    /// Mirrors the extension's validation: returns every problem found.
    pub fn verify(&self) -> Vec<String> {
        let mut errors = Vec::new();
        for f in &self.scan_folders {
            if !std::path::Path::new(f).is_dir() {
                errors.push(format!("Scan folder does not exist: {f}"));
            }
        }
        if !(1..=12).contains(&self.max_scan_depth) {
            errors.push("Max scan depth must be between 1 and 12.".into());
        }
        if !(1..=20).contains(&self.max_categories) {
            errors.push("Categories per game must be between 1 and 20.".into());
        }
        errors
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn split_list_trims_and_dedupes_case_insensitively() {
        assert_eq!(split_list(" a, B ;b,,c "), vec!["a", "B", "c"]);
    }

    #[test]
    fn round_trips_and_tolerates_missing_fields() {
        let t = tempfile::tempdir().unwrap();
        let p = t.path().join("nested").join("settings.json");
        let s = Settings { scan_folders: vec!["D:/Games".into()], max_categories: 3, ..Default::default() };
        s.save_to(&p).unwrap();
        assert_eq!(Settings::load_from(&p), s);

        std::fs::write(&p, r#"{"max_categories": 9}"#).unwrap();
        let loaded = Settings::load_from(&p);
        assert_eq!(loaded.max_categories, 9);
        assert!(loaded.unblock_files);
        assert_eq!(Settings::load_from(&t.path().join("missing.json")), Settings::default());
    }

    #[test]
    fn verify_reports_bad_values() {
        let s = Settings { scan_folders: vec!["Z:/nope/nope".into()], max_scan_depth: 0, max_categories: 99, ..Default::default() };
        assert_eq!(s.verify().len(), 3);
        assert!(Settings::default().verify().is_empty());
    }
}
