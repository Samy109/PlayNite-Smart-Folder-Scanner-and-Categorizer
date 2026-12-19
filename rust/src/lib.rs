//! Smart Folder Scanner core: picks the one real executable in each game folder, cleans folder names into
//! game names, matches games to Steam, builds descriptive categories and unblocks downloaded files.
//!
//! The Playnite extension (a thin .NET shim, because Playnite only loads .NET extensions) loads this crate as
//! `smart_folder_scanner.dll` and drives it through [`ffi`], which carries the JSON commands of [`cli`].

pub mod categories;
pub mod cli;
pub mod exe_scanner;
pub mod folder_scanner;
pub mod ffi;
pub mod name_cleaner;
pub mod name_tools;
pub mod pe_info;
pub mod steam_matcher;
pub mod steam_store;
pub mod unblock;

pub use exe_scanner::{scan_game_folder, Confidence, ExeCandidate, GameScanResult, ScanOptions, ScanStatus};
pub use folder_scanner::{game_folders, scan_root};
pub use steam_store::{SteamAppInfo, SteamStore};
