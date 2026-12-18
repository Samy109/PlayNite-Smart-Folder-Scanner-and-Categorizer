//! Removes Windows' "Mark of the Web" (the Zone.Identifier alternate data stream that downloads carry) from every
//! file in a game folder, which is what Explorer's "Unblock" does. Without it, Windows asks
//! "Do you want to run this file?" when the game starts.

use crate::exe_scanner::is_link;
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct UnblockResult {
    pub files_checked: u32,
    pub unblocked: u32,
    pub failed: u32,
}

/// Deletes `<file>:Zone.Identifier`. `Ok(true)` = removed, `Ok(false)` = nothing to remove.
#[cfg(windows)]
fn remove_zone_identifier(file: &Path) -> std::io::Result<bool> {
    // \\?\ prefix: long paths and no path parsing (the ':' of the stream name is otherwise rejected)
    let mut stream = std::ffi::OsString::from(r"\\?\");
    stream.push(file.as_os_str());
    stream.push(":Zone.Identifier");
    match std::fs::remove_file(PathBuf::from(stream)) {
        Ok(()) => Ok(true),
        Err(e) if matches!(e.kind(), std::io::ErrorKind::NotFound) => Ok(false),
        Err(e) => Err(e),
    }
}

#[cfg(not(windows))]
fn remove_zone_identifier(_file: &Path) -> std::io::Result<bool> {
    Ok(false)
}

pub fn unblock_folder(root: &Path) -> UnblockResult {
    let mut result = UnblockResult::default();
    if root.as_os_str().is_empty() || !root.is_dir() {
        return result;
    }

    let mut stack: Vec<PathBuf> = vec![root.to_path_buf()];
    while let Some(dir) = stack.pop() {
        let Ok(entries) = std::fs::read_dir(&dir) else { continue };
        for entry in entries.flatten() {
            let path = entry.path();
            let Ok(ft) = entry.file_type() else { continue };
            if ft.is_dir() {
                if !is_link(&path) {
                    // don't follow junctions/symlinks
                    stack.push(path);
                }
            } else if ft.is_file() {
                result.files_checked += 1;
                match remove_zone_identifier(&path) {
                    Ok(true) => result.unblocked += 1,
                    Ok(false) => {}
                    Err(_) => result.failed += 1,
                }
            }
        }
    }
    result
}

#[cfg(all(test, windows))]
mod tests {
    use super::*;

    #[test]
    fn removes_zone_identifier_streams_only_where_present() {
        let t = tempfile::tempdir().unwrap();
        let blocked = t.path().join("sub").join("game.exe");
        std::fs::create_dir_all(blocked.parent().unwrap()).unwrap();
        std::fs::write(&blocked, b"x").unwrap();
        std::fs::write(t.path().join("clean.dll"), b"x").unwrap();

        let mut stream = blocked.as_os_str().to_owned();
        stream.push(":Zone.Identifier");
        std::fs::write(PathBuf::from(&stream), "[ZoneTransfer]\r\nZoneId=3\r\n").unwrap();

        let r = unblock_folder(t.path());
        assert_eq!(r, UnblockResult { files_checked: 2, unblocked: 1, failed: 0 });
        assert!(std::fs::read(PathBuf::from(&stream)).is_err());
        // second pass finds nothing left to do
        assert_eq!(unblock_folder(t.path()).unblocked, 0);
    }
}
