//! JSON command line used by the Playnite extension (and handy for scripts).
//!
//! Every command prints exactly one JSON document to stdout and exits 0, or prints `{"error": "..."}` and exits 1.
//! The document shapes are the serde forms of the library types; `PROTOCOL_VERSION` is bumped on breaking changes.
//!
//! ```text
//! smart-folder-scanner version
//! smart-folder-scanner scan --root <dir> [--ignore a,b] [--max-depth N]
//! smart-folder-scanner folders --root <dir> [--ignore a,b]
//! smart-folder-scanner scan-folder --folder <dir> [--name <game name>] [--max-depth N]
//! smart-folder-scanner clean-name --text <folder name>
//! smart-folder-scanner steam --name <game name>
//! smart-folder-scanner steam-app --id <app id>
//! smart-folder-scanner categories [--max N] --tags "Tag One|Tag Two|..."
//! smart-folder-scanner unblock --folder <dir>
//! smart-folder-scanner download --url <url> --out <file>
//! smart-folder-scanner serve        (stdin: one JSON array of the arguments above per line; stdout: one document per line)
//! ```

use crate::exe_scanner::{scan_game_folder, ScanOptions};
use crate::folder_scanner::{game_folders, scan_root};
use crate::settings::split_list;
use crate::steam_store::SteamStore;
use crate::{categories, name_cleaner, unblock};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::path::{Path, PathBuf};

pub const PROTOCOL_VERSION: u32 = 1;

struct Args {
    command: String,
    flags: HashMap<String, String>,
}

fn parse(args: &[String]) -> Result<Args, String> {
    let mut it = args.iter();
    let command = it.next().ok_or("missing command")?.clone();
    let mut flags = HashMap::new();
    while let Some(flag) = it.next() {
        let name = flag.strip_prefix("--").ok_or_else(|| format!("unexpected argument '{flag}'"))?;
        let value = it.next().ok_or_else(|| format!("--{name} needs a value"))?;
        flags.insert(name.to_string(), value.clone());
    }
    Ok(Args { command, flags })
}

impl Args {
    fn get(&self, name: &str) -> Option<&str> {
        self.flags.get(name).map(String::as_str)
    }

    fn require(&self, name: &str) -> Result<&str, String> {
        self.get(name).ok_or_else(|| format!("--{name} is required"))
    }

    fn number(&self, name: &str) -> Result<Option<usize>, String> {
        self.get(name)
            .map(|v| v.parse::<usize>().map_err(|_| format!("--{name} must be a whole number")))
            .transpose()
    }

    fn options(&self) -> Result<ScanOptions, String> {
        let mut o = ScanOptions::default();
        if let Some(d) = self.number("max-depth")? {
            if !(1..=12).contains(&d) {
                return Err("--max-depth must be between 1 and 12".into());
            }
            o.max_depth = d;
        }
        Ok(o)
    }
}

/// Runs one command and returns its JSON document.
pub fn run(args: &[String]) -> Result<Value, String> {
    let a = parse(args)?;
    match a.command.as_str() {
        "version" => Ok(json!({
            "protocol": PROTOCOL_VERSION,
            "version": env!("CARGO_PKG_VERSION"),
        })),
        "scan" => {
            let root = PathBuf::from(a.require("root")?);
            if !root.is_dir() {
                return Err(format!("root folder does not exist: {}", root.display()));
            }
            let ignored = split_list(a.get("ignore").unwrap_or(""));
            let results = scan_root(&root, &ignored, &a.options()?);
            Ok(json!({ "protocol": PROTOCOL_VERSION, "results": results }))
        }
        "folders" => {
            let root = PathBuf::from(a.require("root")?);
            let ignored = split_list(a.get("ignore").unwrap_or(""));
            let folders: Vec<String> =
                game_folders(&root, &ignored).iter().map(|p| p.to_string_lossy().into_owned()).collect();
            Ok(json!({ "protocol": PROTOCOL_VERSION, "folders": folders }))
        }
        "scan-folder" => {
            let folder = PathBuf::from(a.require("folder")?);
            if !folder.is_dir() {
                return Err(format!("folder does not exist: {}", folder.display()));
            }
            let result = scan_game_folder(&folder, a.get("name"), &a.options()?);
            Ok(json!({ "protocol": PROTOCOL_VERSION, "result": result }))
        }
        "clean-name" => Ok(json!({ "name": name_cleaner::clean(a.require("text")?) })),
        "steam" => {
            let (app, score) = SteamStore::new().find(a.require("name")?);
            Ok(json!({ "protocol": PROTOCOL_VERSION, "found": app.is_some(), "score": score, "app": app }))
        }
        "steam-app" => {
            let id: u32 = a.require("id")?.parse().map_err(|_| "--id must be a Steam app id".to_string())?;
            let app = SteamStore::new().get_app(id);
            Ok(json!({ "protocol": PROTOCOL_VERSION, "found": app.is_some(), "score": 1.0, "app": app }))
        }
        "categories" => {
            let max = a.number("max")?.unwrap_or(6);
            let tags: Vec<&str> = a.get("tags").unwrap_or("").split('|').collect();
            Ok(json!({ "categories": categories::build(&tags, max) }))
        }
        "unblock" => {
            let folder = a.require("folder")?;
            Ok(serde_json::to_value(unblock::unblock_folder(Path::new(folder))).map_err(|e| e.to_string())?)
        }
        "download" => {
            let ok = SteamStore::new().download(a.require("url")?, Path::new(a.require("out")?));
            Ok(json!({ "ok": ok }))
        }
        other => Err(format!("unknown command '{other}'")),
    }
}

/// Long-lived mode for the Playnite extension: reads one JSON array of CLI arguments per line from `input`
/// (`["scan-folder","--folder","D:\\Games\\X"]`) and writes one JSON document per line to `out`, in order.
/// A bad request gets an `{"error": ...}` line; the loop only ends when `input` does.
pub fn serve(input: impl std::io::BufRead, mut out: impl std::io::Write) -> std::io::Result<()> {
    for line in input.lines() {
        let line = line?;
        if line.trim().is_empty() {
            continue;
        }
        let response = match serde_json::from_str::<Vec<String>>(&line) {
            Ok(args) if args.first().map(String::as_str) == Some("serve") => {
                json!({ "error": "'serve' cannot be nested" })
            }
            Ok(args) => run(&args).unwrap_or_else(|e| json!({ "error": e })),
            Err(e) => json!({ "error": format!("bad request: {e}") }),
        };
        writeln!(out, "{response}")?;
        out.flush()?;
    }
    Ok(())
}

/// Entry point for the binary's command-line mode. Returns the process exit code.
pub fn main_with(args: &[String]) -> i32 {
    if args.len() == 1 && args[0] == "serve" {
        let stdin = std::io::stdin();
        let stdout = std::io::stdout();
        return match serve(stdin.lock(), stdout.lock()) {
            Ok(()) => 0,
            Err(_) => 1,
        };
    }
    match run(args) {
        Ok(doc) => {
            println!("{doc}");
            0
        }
        Err(e) => {
            println!("{}", json!({ "error": e }));
            1
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn s(v: &[&str]) -> Vec<String> {
        v.iter().map(|x| x.to_string()).collect()
    }

    #[test]
    fn version_reports_protocol() {
        let v = run(&s(&["version"])).unwrap();
        assert_eq!(v["protocol"], PROTOCOL_VERSION);
    }

    #[test]
    fn clean_name_and_categories_commands() {
        assert_eq!(run(&s(&["clean-name", "--text", "Road.to.Vostok-v0.1.2"])).unwrap()["name"], "Road to Vostok");
        let c = run(&s(&["categories", "--max", "2", "--tags", "Singleplayer|World War II|Wargame|Tanks"])).unwrap();
        assert_eq!(c["categories"], json!(["World War II", "Wargame"]));
    }

    #[test]
    fn scan_emits_the_json_the_plugin_reads() {
        let t = tempfile::tempdir().unwrap();
        let game = t.path().join("Half.Sword.v1.0");
        std::fs::create_dir_all(game.join("HalfSword_Data")).unwrap();
        std::fs::write(game.join("HalfSword.exe"), vec![0u8; 2048]).unwrap();
        std::fs::write(game.join("UnityCrashHandler64.exe"), b"x").unwrap();
        let root = t.path().to_string_lossy().into_owned();

        let v = run(&s(&["scan", "--root", &root])).unwrap();
        let r = &v["results"][0];
        assert_eq!(v["protocol"], PROTOCOL_VERSION);
        assert_eq!(r["name"], "Half Sword");
        assert_eq!(r["status"], "Ok");
        assert_eq!(r["confidence"], "High");
        assert!(r["chosen"]["full_path"].as_str().unwrap().ends_with("HalfSword.exe"));
        assert_eq!(r["rejected_candidates"][0]["reject_reason"], "known non-game executable");
    }

    #[test]
    fn serve_answers_one_line_per_request_and_survives_bad_ones() {
        let input = concat!(
            "[\"version\"]\n",
            "\n",
            "not json\n",
            "[\"clean-name\",\"--text\",\"Half_Sword [GOG]\"]\n",
            "[\"serve\"]\n",
            "[\"nope\"]\n",
        );
        let mut out = Vec::new();
        serve(std::io::Cursor::new(input), &mut out).unwrap();
        let lines: Vec<Value> = String::from_utf8(out).unwrap().lines().map(|l| serde_json::from_str(l).unwrap()).collect();
        assert_eq!(lines.len(), 5);
        assert_eq!(lines[0]["protocol"], PROTOCOL_VERSION);
        assert!(lines[1]["error"].as_str().unwrap().starts_with("bad request"));
        assert_eq!(lines[2]["name"], "Half Sword");
        assert!(lines[3]["error"].as_str().unwrap().contains("nested"));
        assert!(lines[4]["error"].as_str().unwrap().contains("unknown command"));
    }

    #[test]
    fn bad_input_is_an_error_not_a_panic() {
        assert!(run(&s(&[])).is_err());
        assert!(run(&s(&["nope"])).is_err());
        assert!(run(&s(&["scan"])).unwrap_err().contains("--root"));
        assert!(run(&s(&["scan", "--root", "Z:/not/here"])).is_err());
        assert!(run(&s(&["scan", "--root", ".", "--max-depth", "99"])).is_err());
        assert!(run(&s(&["scan", "--root"])).is_err());
    }
}
