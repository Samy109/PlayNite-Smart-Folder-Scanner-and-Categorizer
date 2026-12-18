//! Treats every immediate sub-folder of a library root as one game.

use crate::exe_scanner::{scan_game_folder, GameScanResult, ScanOptions};
use std::collections::HashSet;
use std::path::{Path, PathBuf};

#[cfg(windows)]
fn is_hidden_or_system(path: &Path) -> bool {
    use std::os::windows::fs::MetadataExt;
    const HIDDEN: u32 = 0x2;
    const SYSTEM: u32 = 0x4;
    std::fs::metadata(path).map(|m| m.file_attributes() & (HIDDEN | SYSTEM) != 0).unwrap_or(true)
}

#[cfg(not(windows))]
fn is_hidden_or_system(path: &Path) -> bool {
    path.file_name().is_some_and(|n| n.to_string_lossy().starts_with('.'))
}

pub fn game_folders(root: &Path, ignored_names: &[String]) -> Vec<PathBuf> {
    if root.as_os_str().is_empty() || !root.is_dir() {
        return Vec::new();
    }

    let ignored: HashSet<String> = ignored_names
        .iter()
        .map(|s| s.trim().to_lowercase())
        .filter(|s| !s.is_empty())
        .collect();

    let Ok(entries) = std::fs::read_dir(root) else { return Vec::new() };
    let mut dirs: Vec<PathBuf> =
        entries.flatten().filter(|e| e.file_type().is_ok_and(|t| t.is_dir())).map(|e| e.path()).collect();
    dirs.sort_by_key(|d| d.to_string_lossy().to_lowercase());

    dirs.into_iter()
        .filter(|d| {
            let name = d.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
            let lower = name.to_lowercase();
            !(ignored.contains(&lower) || name.starts_with('$') || lower == "system volume information")
                && !is_hidden_or_system(d)
        })
        .collect()
}

pub fn scan_root(root: &Path, ignored_names: &[String], options: &ScanOptions) -> Vec<GameScanResult> {
    game_folders(root, ignored_names)
        .into_iter()
        .map(|folder| scan_game_folder(&folder, None, options))
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn lists_game_folders_sorted_and_skips_ignored() {
        let t = tempfile::tempdir().unwrap();
        for d in ["Zeta", "alpha", "$RECYCLE.BIN", "System Volume Information", "Skip Me"] {
            std::fs::create_dir_all(t.path().join(d)).unwrap();
        }
        std::fs::write(t.path().join("file.txt"), "x").unwrap();
        let names: Vec<String> = game_folders(t.path(), &["skip me".to_string()])
            .iter()
            .map(|p| p.file_name().unwrap().to_string_lossy().into_owned())
            .collect();
        assert_eq!(names, vec!["alpha", "Zeta"]);
    }

    #[test]
    fn missing_root_gives_nothing() {
        assert!(game_folders(Path::new("Z:/definitely/not/here"), &[]).is_empty());
    }
}
