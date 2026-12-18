//! Prints, in the same format as the original C# core's comparison harness, what this engine says about a corpus of
//! folder names, name pairs, Steam result lists, tag lists and fake game folders. Used once to prove the port
//! behaves identically to the code it replaced; kept so the check can be repeated.
use smart_folder_scanner::steam_matcher::{pick_best, SteamSearchHit};
use smart_folder_scanner::{categories, folder_scanner, name_cleaner, name_tools, ScanOptions};
use std::fs;
use std::path::Path;

fn lines(p: &Path) -> Vec<String> {
    fs::read_to_string(p).unwrap().lines().map(str::to_string).collect()
}

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let (dir, out) = (Path::new(&args[1]), Path::new(&args[2]));
    fs::create_dir_all(out).unwrap();
    let write = |name: &str, v: Vec<String>| fs::write(out.join(name), v.join("\n") + "\n").unwrap();

    write("names.txt", lines(&dir.join("names.txt")).iter().map(|n| name_cleaner::clean(n)).collect());

    write(
        "sim.txt",
        lines(&dir.join("sim.txt"))
            .iter()
            .filter(|l| !l.is_empty())
            .map(|l| {
                let p: Vec<&str> = l.split('\t').collect();
                let c = p.get(1).copied().unwrap_or("");
                format!("{:.6} {:.6}", name_tools::similarity(p[0], c), name_tools::similarity_with(p[0], c, false))
            })
            .collect(),
    );

    write(
        "pick.txt",
        lines(&dir.join("pick.txt"))
            .iter()
            .filter(|l| !l.is_empty())
            .map(|l| {
                let p: Vec<&str> = l.split('\t').collect();
                let hits: Vec<SteamSearchHit> = p[1].split('|').enumerate().map(|(i, n)| SteamSearchHit::app(i as u32 + 1, n)).collect();
                let (best, score) = pick_best(p[0], &hits);
                format!("{} {:.6}", best.map(|b| format!("{}:{}", b.app_id, b.name)).unwrap_or_else(|| "none".into()), score)
            })
            .collect(),
    );

    write(
        "cat.txt",
        lines(&dir.join("cat.txt"))
            .iter()
            .filter(|l| !l.is_empty())
            .map(|l| {
                let p: Vec<&str> = l.split('\t').collect();
                let tags: Vec<&str> = if p.len() > 1 && !p[1].is_empty() { p[1].split('|').collect() } else { vec![] };
                categories::build(&tags, p[0].parse().unwrap()).join("|")
            })
            .collect(),
    );

    let mut out_lines = Vec::new();
    for r in folder_scanner::scan_root(&dir.join("trees"), &[], &ScanOptions::default()) {
        let mut s = format!(
            "{} | {} | {:?} | {:?} | {}",
            r.folder_name,
            r.name,
            r.status,
            r.confidence,
            r.chosen.as_ref().map(|c| c.relative_path.clone()).unwrap_or_else(|| "-".into())
        );
        for c in &r.candidates {
            s += &format!(" ;; {}={:.6} [{}]", c.relative_path, c.score, c.reasons.join(","));
        }
        let mut rejected: Vec<_> = r.rejected_candidates.iter().collect();
        rejected.sort_by(|a, b| a.relative_path.cmp(&b.relative_path));
        for c in rejected {
            s += &format!(" !! {}={}", c.relative_path, c.reject_reason);
        }
        out_lines.push(s);
    }
    write("trees.txt", out_lines);
}
