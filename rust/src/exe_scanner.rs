//! Picks the single executable that actually starts the game inside a game folder.
//!
//! Every exe is scored on: how well its name / version-info matches the game name, engine structure
//! (Unity "X_Data", Unreal root stubs vs "-Shipping" binaries), PE type (GUI vs console, 64 vs 32 bit),
//! depth, size and a long list of things that are known not to be games (redists, crash handlers,
//! uninstallers, launchers, editors, servers, config tools...).

use crate::name_cleaner::{self, ci};
use crate::name_tools;
use crate::pe_info::{PeInfo, PeSubsystem};
use fancy_regex::Regex;
use serde::{Deserialize, Serialize};
use std::collections::HashSet;
use std::path::{Path, PathBuf};
use std::sync::LazyLock;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum ScanStatus {
    Ok,
    NoExecutable,
    InstallerOnly,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
pub enum Confidence {
    None,
    Low,
    Medium,
    High,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExeCandidate {
    pub full_path: PathBuf,
    pub relative_path: String,
    pub depth: usize,
    pub size: u64,
    pub score: f64,
    pub rejected: bool,
    pub reject_reason: String,
    pub reasons: Vec<String>,
    #[serde(skip)]
    is_unreal_stub: bool,
    #[serde(skip)]
    is_unreal_shipping: bool,
}

impl ExeCandidate {
    fn new(full_path: PathBuf, relative_path: String, depth: usize, size: u64) -> Self {
        ExeCandidate {
            full_path,
            relative_path,
            depth,
            size,
            score: 0.0,
            rejected: false,
            reject_reason: String::new(),
            reasons: Vec::new(),
            is_unreal_stub: false,
            is_unreal_shipping: false,
        }
    }

    fn add(&mut self, points: f64, reason: impl AsRef<str>) {
        if points.abs() < 0.05 {
            return;
        }
        self.score += points;
        let sign = if points > 0.0 { "+" } else { "" };
        self.reasons.push(format!("{sign}{} {}", fmt0(points), reason.as_ref()));
    }

    pub fn file_name(&self) -> String {
        self.full_path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default()
    }

    fn stem(&self) -> String {
        self.full_path.file_stem().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default()
    }
}

/// Like .NET's `ToString("0.00")`: 15 significant digits first, then halves round away from zero (so 0.725 shows
/// as 0.73, where a plain binary-exact format would say 0.72).
fn fmt2(v: f64) -> String {
    let x: f64 = format!("{v:.14e}").parse().unwrap_or(v);
    let r = if x < 0.0 { -((-x * 100.0) + 0.5).floor() / 100.0 } else { (x * 100.0 + 0.5).floor() / 100.0 };
    format!("{r:.2}")
}

/// Like .NET's `ToString("0")`: rounds halves away from zero.
fn fmt0(v: f64) -> String {
    let r = if v < 0.0 { -((-v) + 0.5).floor() } else { (v + 0.5).floor() };
    format!("{}", r as i64)
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct GameScanResult {
    pub folder_path: PathBuf,
    pub folder_name: String,
    pub name: String,
    pub status: ScanStatus,
    pub confidence: Confidence,
    pub chosen: Option<ExeCandidate>,
    /// Surviving candidates, best first.
    pub candidates: Vec<ExeCandidate>,
    pub rejected_candidates: Vec<ExeCandidate>,
}

impl GameScanResult {
    pub fn runner_up(&self) -> Option<&ExeCandidate> {
        self.candidates.get(1)
    }
}

#[derive(Debug, Clone, Copy)]
pub struct ScanOptions {
    pub max_depth: usize,
    pub max_executables: usize,
}

impl Default for ScanOptions {
    fn default() -> Self {
        ScanOptions { max_depth: 6, max_executables: 2000 }
    }
}

// ---- hard rejects ------------------------------------------------------------------------------

static INSTALLER_NAME: LazyLock<Regex> = LazyLock::new(|| {
    ci(r"^(unins\d*|uninst.*|uninstall.*|setup.*|.*[-_ ]setup|install(er)?|.*installer.*|install[-_ ].*|autorun|gdfinstall)$")
});

static REJECT_NAME: LazyLock<Regex> = LazyLock::new(|| {
    ci(concat!(
        r"^(",
        r"vc_?redist.*|vcredist.*|dxsetup|dxwebsetup|directx.*|oalinst|dotnetfx.*|ndp\d+.*|windowsdesktop-runtime.*|dotnet-runtime.*|",
        r"ue\dredist.*|ue4prereqsetup.*|.*prereq.*|physx.*setup.*|xnafx.*|",
        r"crashreportclient|unitycrashhandler(32|64)?|crashpad_handler|crashsender.*|crashhandler.*|crashreporter.*|bssndrpt.*|bugsplat.*|",
        r"createdump|unrealcefsubprocess|epicwebhelper|cefsharp\..*|.*browsersubprocess|qtwebengineprocess|cefprocess|",
        r"(ue3)?shadercompileworker|unrealpak|unrealversionselector|quicksfv|7z|7za|7zg|unrar|rar|winrar|elevate|notification_helper|",
        r"easyanticheat(_eos)?_setup|eac_setup|beservice.*|battleye.*installer|steamerrorreporter|steamservice|steam_dll|",
        r"python[w0-9.]*|java[w]?|jabswitch|jjs|keytool|kinit|klist|ktab|orbd|pack200|rmid|rmiregistry|servertool|tnameserv|unpack200|",
        r"node|cmd|powershell|conhost|vrmonitor|lame|ffmpeg|ffprobe|dxdiag|regsvr32|msiexec|",
        r"(tools|launcher|crs)-?(handler|uploader)|cleanup|touchup|vp6install",
        r")$"
    ))
});

static REJECT_DIRS: LazyLock<HashSet<&'static str>> = LazyLock::new(|| {
    HashSet::from([
        "_commonredist", "commonredist", "_redist", "redist", "redistributable", "redistributables",
        "directx", "vcredist", "dotnet", "dotnetfx", "__installer", "_installer", "installer",
        "installers", "$pluginsdir", "__macosx", "prerequisites", "prereqs", "prereq", "_support",
        "support", "melonloader", "bepinex", "userlibs", "unity_cloud_interop", "monobleedingedge",
        "jre", "jdk", "java", "python", "easyanticheat", "battleye", "crashreporter", "crashpad",
        "cef", "swiftshader", "$recycle.bin", "system volume information", "_steamworks",
        "steamworks shared", "uninstall", "uninstaller",
    ])
});

// ---- soft penalties -------------------------------------------------------------------------------

struct Penalty {
    pattern: Regex,
    points: f64,
    reason: &'static str,
}

static NAME_PENALTIES: LazyLock<Vec<Penalty>> = LazyLock::new(|| {
    let p = |pattern: &str, points: f64, reason: &'static str| Penalty {
        pattern: ci(pattern),
        points,
        reason,
    };
    vec![
        p("launcher|launch[-_ ]?pad", -35.0, "launcher"),
        p("config|settings|setup|options|cfg|configurator", -45.0, "settings/config tool"),
        p(r"editor|modtool|moddingtool|modkit|devkit|toolkit|sdk|tools?$|^tools?", -40.0, "editor/tool"),
        p(r"server|dedicated|(^|[-_ ])ds$|srcds|_srv", -40.0, "server"),
        p("benchmark", -30.0, "benchmark"),
        p("crash|report|dump|debug", -60.0, "crash/debug tool"),
        p(r"updat|patcher|^patch|[-_ ]patch$", -50.0, "updater/patcher"),
        p("helper|service|browser|agent|overlay|subprocess|webview|renderer", -45.0, "helper process"),
        p("install|cleanup|touchup|register|activat|redist|prereq|repair|verify|integrity", -60.0, "installer/maintenance"),
        p("loader|inject|bootstrap|wrapper|proxy", -20.0, "loader/bootstrapper"),
        p(
            r"(^|[-_ ])(dx9|dx10|dx11|d3d9|d3d11|legacy|safe|safemode|compat|vulkan|opengl|vr)([-_ ]|$)|_fpb$",
            -8.0,
            "alternate render/variant build",
        ),
        p("^(test|demo|sample|example)s?$", -20.0, "test/sample"),
    ]
});

static TOOL_WORDS: LazyLock<Regex> = LazyLock::new(|| {
    ci(r"\b(editor|launcher|server|dedicated|config\w*|settings|setup|tools?|sdk|benchmark|updater|patcher|crash|uninstall\w*|installer|map maker|level editor|mod ?kit)\b")
});

static NOISE_FOR_NAME: LazyLock<Regex> = LazyLock::new(|| {
    ci(r"[-_ .]?(win(32|64)|x(64|86)|dx(9|1[0-2])|d3d(9|1[0-2])|vulkan|opengl|-?shipping|64bit|32bit|_fpb)(?![a-z])")
});

static GENERIC_GAME_NAMES: LazyLock<HashSet<&'static str>> = LazyLock::new(|| {
    HashSet::from(["game", "play", "start", "main", "run", "launch", "app", "client"])
});

static PENALISED_DIRS: LazyLock<HashSet<&'static str>> = LazyLock::new(|| {
    HashSet::from([
        "tools", "tool", "editor", "editors", "sdk", "server", "servers", "dedicated", "launcher",
        "resources", "plugins", "mods", "extras", "bonus", "docs", "documentation", "manual",
        "utils", "utilities", "engine", "thirdparty", "third_party", "3rdparty", "redistrib",
        "benchmark", "modding", "devtools", "sandbox", "test", "tests",
    ])
});

static BIT32_DIRS: LazyLock<HashSet<&'static str>> =
    LazyLock::new(|| HashSet::from(["win32", "x86", "32bit", "bin32", "binaries32", "32"]));

const BIT64_DIRS: &[&str] = &["win64", "x64", "64bit", "bin64", "binaries64", "64"];

static BITNESS_SUFFIX: LazyLock<Regex> =
    LazyLock::new(|| ci(r"^[-_ .]?(x?64|x?86|32|64bit|32bit)$"));

static DESC_REJECT: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"uninstall|redistributable|self-extract|installer|crash ?report|crash ?handler|setup/uninstall").unwrap()
});
static VERSION_TOOL: LazyLock<Regex> =
    LazyLock::new(|| ci(r"\b(launcher|updater|configurat|settings|editor|server)\b"));
static STEM_TOOL: LazyLock<Regex> =
    LazyLock::new(|| ci("launcher|updat|config|settings|editor|server"));
static UNREAL_SHIPPING_PLATFORM: LazyLock<Regex> =
    LazyLock::new(|| ci(r"-(Win64|Win32|WinGDK|WinGRTS)-Shipping$"));
static UNREAL_SHIPPING: LazyLock<Regex> = LazyLock::new(|| ci("-Shipping$"));

fn is_match(re: &Regex, text: &str) -> bool {
    re.is_match(text).unwrap_or(false)
}

fn lower(s: &str) -> String {
    s.to_lowercase()
}

fn file_name_of(p: &Path) -> String {
    p.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default()
}

fn dir_exists(p: &Path) -> bool {
    p.is_dir()
}

pub fn scan_game_folder(
    folder_path: &Path,
    game_name: Option<&str>,
    options: &ScanOptions,
) -> GameScanResult {
    let trimmed = folder_path.to_string_lossy().trim_end_matches(['\\', '/']).to_string();
    let folder_name = file_name_of(Path::new(&trimmed));
    let name = game_name.map(str::to_string).unwrap_or_else(|| name_cleaner::clean(&folder_name));
    let mut result = GameScanResult {
        folder_path: folder_path.to_path_buf(),
        folder_name,
        name,
        status: ScanStatus::NoExecutable,
        confidence: Confidence::None,
        chosen: None,
        candidates: Vec::new(),
        rejected_candidates: Vec::new(),
    };

    let all = enumerate_executables(folder_path, options);
    let mut survivors: Vec<ExeCandidate> = Vec::new();
    let mut installer_seen = false;

    for mut c in all {
        let stem = c.stem();
        if is_match(&INSTALLER_NAME, &stem) {
            c.rejected = true;
            c.reject_reason = "installer/uninstaller".into();
            installer_seen |= !lower(&stem).starts_with("unins");
        } else if is_match(&REJECT_NAME, &stem) {
            c.rejected = true;
            c.reject_reason = "known non-game executable".into();
        }

        if c.rejected {
            result.rejected_candidates.push(c);
        } else {
            survivors.push(c);
        }
    }

    for c in &mut survivors {
        score(c, &result.name, folder_path);
    }

    // Version-info can reveal installers/crash tools the file name did not
    let (rejected_now, mut survivors): (Vec<_>, Vec<_>) =
        survivors.into_iter().partition(|c| c.rejected);
    for c in rejected_now {
        if c.reject_reason.contains("installer") {
            installer_seen = true;
        }
        result.rejected_candidates.push(c);
    }

    // "wic_online" / "TS4_x64_fpb" / "Game-DX12": a suffixed variant of another exe in the same folder
    let variant_of: Vec<Option<String>> = survivors
        .iter()
        .enumerate()
        .map(|(i, c)| {
            let stem = c.stem();
            let dir = c.full_path.parent().map(|p| lower(&p.to_string_lossy()));
            survivors
                .iter()
                .enumerate()
                .find(|(j, o)| {
                    *j != i
                        && o.full_path.parent().map(|p| lower(&p.to_string_lossy())) == dir
                        && is_suffix_variant(&stem, &o.stem())
                })
                .map(|(_, o)| o.file_name())
        })
        .collect();
    for (c, base) in survivors.iter_mut().zip(variant_of) {
        if let Some(base) = base {
            c.add(-12.0, format!("variant of {base}"));
        }
    }

    // Unreal: prefer the root launcher stub over the deep -Shipping binary when both are present
    let has_stub = survivors.iter().any(|c| c.is_unreal_stub);
    for c in survivors.iter_mut().filter(|c| c.is_unreal_shipping) {
        if has_stub {
            c.add(-40.0, "Unreal -Shipping binary (root launcher present)");
        } else {
            c.add(25.0, "Unreal -Shipping binary (no root launcher)");
        }
    }

    survivors.sort_by(|a, b| {
        b.score
            .partial_cmp(&a.score)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then(a.depth.cmp(&b.depth))
            .then(a.relative_path.chars().count().cmp(&b.relative_path.chars().count()))
    });
    result.candidates = survivors;

    if result.candidates.is_empty() {
        result.status = if installer_seen { ScanStatus::InstallerOnly } else { ScanStatus::NoExecutable };
        result.confidence = Confidence::None;
        return result;
    }

    result.status = ScanStatus::Ok;
    result.chosen = Some(result.candidates[0].clone());
    if result.candidates.len() == 1 {
        result.confidence = Confidence::High;
    } else {
        // A DX9 / 32-bit / "_fpb" build of the same exe is not a competing choice; measure the margin
        // against the best genuinely different executable.
        let chosen = &result.candidates[0];
        let rival = result.candidates.iter().skip(1).find(|c| !same_family(chosen, c));
        match rival {
            None => result.confidence = Confidence::High,
            Some(rival) => {
                let margin = chosen.score - rival.score;
                result.confidence = if margin >= 40.0 {
                    Confidence::High
                } else if margin >= 15.0 {
                    Confidence::Medium
                } else {
                    Confidence::Low
                };
            }
        }
    }

    result
}

fn score(c: &mut ExeCandidate, game_name: &str, _root: &Path) {
    let dir = c.full_path.parent().map(Path::to_path_buf).unwrap_or_default();
    let stem = c.stem();
    let pe = PeInfo::read(&c.full_path);

    // --- version info based rejection
    let desc = lower(&format!("{} {}", pe.file_description, pe.product_name));
    if is_match(&DESC_REJECT, &desc) {
        c.rejected = true;
        c.reject_reason = if desc.contains("crash") {
            "crash handler (version info)".into()
        } else {
            "installer (version info)".into()
        };
        return;
    }

    // --- name similarity (file name, then version-info names)
    let mut clean_stem = NOISE_FOR_NAME.replace_all(&stem, "").into_owned();
    if clean_stem.trim().is_empty() {
        clean_stem = stem.clone();
    }
    let sim_exe = name_tools::similarity(game_name, &clean_stem);
    // "Blitzkrieg Map Editor" names the game but describes a tool: such version info only counts half
    let version_info_sim = |text: &str, weight: f64| -> f64 {
        if text.is_empty() {
            0.0
        } else {
            weight
                * if is_match(&TOOL_WORDS, text) { 0.5 } else { 1.0 }
                * name_tools::similarity(game_name, text)
        }
    };
    let sim_product = version_info_sim(&pe.product_name, 0.9);
    let sim_desc = version_info_sim(&pe.file_description, 0.85);
    let sim = sim_exe.max(sim_product.max(sim_desc));
    let sim_source = if sim == sim_exe {
        "file name"
    } else if sim == sim_product {
        "product name"
    } else {
        "description"
    };
    c.add(sim * 100.0, format!("name match {} ({sim_source})", fmt2(sim)));

    if GENERIC_GAME_NAMES.contains(lower(&clean_stem).as_str()) {
        c.add(12.0, "generic game exe name");
    }

    // --- engine structure
    if dir_exists(&dir.join(format!("{stem}_Data"))) {
        c.add(60.0, "Unity player (has _Data folder)");
    }

    if dir_exists(&dir.join(&stem).join("Binaries")) {
        c.is_unreal_stub = true;
        c.add(70.0, "Unreal root launcher (matching project folder)");
    } else if dir_exists(&dir.join("Engine")) && has_unreal_project(&dir) {
        c.is_unreal_stub = true;
        c.add(45.0, "Unreal root launcher");
    }

    if is_match(&UNREAL_SHIPPING_PLATFORM, &stem)
        || (is_match(&UNREAL_SHIPPING, &stem) && lower(&c.relative_path).contains("binaries"))
    {
        c.is_unreal_shipping = true;
    }

    // --- PE header
    if pe.is_valid_pe {
        match pe.subsystem {
            PeSubsystem::Console => c.add(-30.0, "console application"),
            PeSubsystem::Gui => c.add(5.0, "GUI application"),
            PeSubsystem::Unknown => {}
        }
        if pe.is_64_bit {
            c.add(8.0, "64-bit");
        }
    } else {
        c.add(-15.0, "not a readable PE file");
    }

    // --- location
    let depth = c.depth;
    c.add(-6.0 * depth as f64, format!("depth {depth}"));

    let segments: Vec<&str> =
        c.relative_path.split(['\\', '/']).filter(|s| !s.is_empty()).collect();
    let dir_segments: Vec<String> =
        segments.iter().take(segments.len().saturating_sub(1)).map(|s| s.to_string()).collect();
    for seg in dir_segments {
        let l = lower(&seg);
        if PENALISED_DIRS.contains(l.as_str()) {
            // the Unreal "Engine" folder is expected; everything in it is tooling
            c.add(if l == "engine" { -40.0 } else { -25.0 }, format!("inside '{seg}' folder"));
        }
    }

    let parent_name = lower(&file_name_of(&dir));
    if BIT32_DIRS.contains(parent_name.as_str()) {
        if let Some(grand) = dir.parent() {
            if BIT64_DIRS.iter().any(|b| dir_exists(&grand.join(b))) {
                c.add(-20.0, "32-bit build with a 64-bit build alongside");
            }
        }
    }

    // --- name-based penalties (each category once)
    for penalty in NAME_PENALTIES.iter() {
        if is_match(&penalty.pattern, &stem) {
            c.add(penalty.points, penalty.reason);
        }
    }

    if !pe.file_description.is_empty()
        && is_match(&VERSION_TOOL, &pe.file_description)
        && !is_match(&STEM_TOOL, &stem)
    {
        c.add(-25.0, "version info says tool/launcher");
    }

    // --- size: real game binaries are big, tools are small (structural bonuses cover tiny stubs)
    let mb = c.size as f64 / (1024.0 * 1024.0);
    c.add((3.0 * (1.0 + mb).log2()).min(15.0), "size");
}

/// Same program in another build flavour: "TS4_x64" / "TS4_DX9_x64", "Diablo III" / "Diablo III64".
fn same_family(a: &ExeCandidate, b: &ExeCandidate) -> bool {
    let sa = a.stem();
    let sb = b.stem();
    if sa.eq_ignore_ascii_case(&sb) || lower(&sa) == lower(&sb) {
        return true;
    }

    let ca = NOISE_FOR_NAME.replace_all(&sa, "").into_owned();
    let cb = NOISE_FOR_NAME.replace_all(&sb, "").into_owned();
    if !ca.is_empty() && lower(&ca) == lower(&cb) {
        return true;
    }

    let (shorter, longer) = if sa.chars().count() <= sb.chars().count() { (&sa, &sb) } else { (&sb, &sa) };
    let (ls, ll) = (lower(shorter), lower(longer));
    ll.starts_with(&ls) && is_match(&BITNESS_SUFFIX, ll.get(ls.len()..).unwrap_or(""))
}

fn is_suffix_variant(stem: &str, base_stem: &str) -> bool {
    let (ls, lb) = (lower(stem), lower(base_stem));
    ls.chars().count() > lb.chars().count() + 1
        && ls.starts_with(&lb)
        && ls[lb.len()..].chars().next().is_some_and(|c| matches!(c, '-' | '_' | ' ' | '.'))
}

fn has_unreal_project(dir: &Path) -> bool {
    let Ok(entries) = std::fs::read_dir(dir) else { return false };
    for entry in entries.flatten() {
        let sub = entry.path();
        if !sub.is_dir() || file_name_of(&sub).eq_ignore_ascii_case("Engine") {
            continue;
        }
        let bin = sub.join("Binaries").join("Win64");
        if let Ok(files) = std::fs::read_dir(&bin) {
            if files.flatten().any(|f| {
                lower(&file_name_of(&f.path())).ends_with("-shipping.exe")
            }) {
                return true;
            }
        }
    }
    false
}

#[cfg(windows)]
fn is_reparse_point(path: &Path) -> bool {
    use std::os::windows::fs::MetadataExt;
    std::fs::symlink_metadata(path)
        .map(|m| m.file_attributes() & 0x400 != 0)
        .unwrap_or(true)
}

#[cfg(not(windows))]
fn is_reparse_point(path: &Path) -> bool {
    std::fs::symlink_metadata(path).map(|m| m.file_type().is_symlink()).unwrap_or(true)
}

pub(crate) fn is_link(path: &Path) -> bool {
    is_reparse_point(path)
}

fn enumerate_executables(root: &Path, options: &ScanOptions) -> Vec<ExeCandidate> {
    let mut found: Vec<ExeCandidate> = Vec::new();
    let mut stack: Vec<(PathBuf, usize)> = vec![(root.to_path_buf(), 0)];
    while let Some((dir, depth)) = stack.pop() {
        if found.len() >= options.max_executables {
            break;
        }
        let Ok(entries) = std::fs::read_dir(&dir) else { continue };
        let mut files: Vec<PathBuf> = Vec::new();
        let mut sub_dirs: Vec<PathBuf> = Vec::new();
        for entry in entries.flatten() {
            let path = entry.path();
            let Ok(ft) = entry.file_type() else { continue };
            if ft.is_dir() {
                sub_dirs.push(path);
            } else if ft.is_file()
                && path.extension().is_some_and(|e| e.eq_ignore_ascii_case("exe"))
            {
                files.push(path);
            }
        }

        for f in files {
            let size = std::fs::metadata(&f).map(|m| m.len()).unwrap_or(0);
            let relative = make_relative(root, &f);
            found.push(ExeCandidate::new(f, relative, depth, size));
        }

        if depth < options.max_depth {
            for sd in sub_dirs {
                if is_reparse_point(&sd) {
                    continue;
                }
                if REJECT_DIRS.contains(lower(&file_name_of(&sd)).as_str()) {
                    continue;
                }
                stack.push((sd, depth + 1));
            }
        }
    }
    found
}

pub fn make_relative(root: &Path, path: &Path) -> String {
    let root_s = root.to_string_lossy().trim_end_matches(['\\', '/']).to_string();
    let path_s = path.to_string_lossy().into_owned();
    let prefix = format!("{root_s}{}", std::path::MAIN_SEPARATOR);
    if lower(&path_s).starts_with(&lower(&prefix)) {
        path_s[prefix.len()..].to_string()
    } else {
        path_s
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    fn touch(root: &Path, rel: &str, size: usize) {
        let p = root.join(rel);
        fs::create_dir_all(p.parent().unwrap()).unwrap();
        fs::write(p, vec![0u8; size]).unwrap();
    }

    fn scan(root: &Path, name: &str) -> GameScanResult {
        scan_game_folder(&root.join(name), None, &ScanOptions::default())
    }

    #[test]
    fn unity_player_beats_helpers() {
        let t = tempfile::tempdir().unwrap();
        touch(t.path(), "Half Sword/HalfSword.exe", 4000);
        fs::create_dir_all(t.path().join("Half Sword/HalfSword_Data")).unwrap();
        touch(t.path(), "Half Sword/UnityCrashHandler64.exe", 100);
        touch(t.path(), "Half Sword/vc_redist.x64.exe", 100);
        touch(t.path(), "Half Sword/Launcher.exe", 100);
        let r = scan(t.path(), "Half Sword");
        assert_eq!(r.status, ScanStatus::Ok);
        assert_eq!(r.chosen.as_ref().unwrap().file_name(), "HalfSword.exe");
        assert!(r.rejected_candidates.iter().any(|c| c.file_name() == "UnityCrashHandler64.exe"));
        assert!(r.rejected_candidates.iter().any(|c| c.file_name() == "vc_redist.x64.exe"));
    }

    #[test]
    fn unreal_root_stub_beats_shipping_binary() {
        let t = tempfile::tempdir().unwrap();
        touch(t.path(), "Cool Game/CoolGame.exe", 300);
        fs::create_dir_all(t.path().join("Cool Game/CoolGame/Binaries/Win64")).unwrap();
        touch(t.path(), "Cool Game/CoolGame/Binaries/Win64/CoolGame-Win64-Shipping.exe", 9000);
        let r = scan(t.path(), "Cool Game");
        assert_eq!(r.chosen.as_ref().unwrap().file_name(), "CoolGame.exe");
    }

    #[test]
    fn unreal_shipping_wins_without_a_root_launcher() {
        let t = tempfile::tempdir().unwrap();
        touch(t.path(), "Cool Game/CoolGame/Binaries/Win64/CoolGame-Win64-Shipping.exe", 9000);
        touch(t.path(), "Cool Game/Engine/Binaries/ThirdParty/Tool.exe", 100);
        let r = scan(t.path(), "Cool Game");
        assert_eq!(r.chosen.as_ref().unwrap().file_name(), "CoolGame-Win64-Shipping.exe");
    }

    #[test]
    fn acronym_exe_matches_game_name() {
        let t = tempfile::tempdir().unwrap();
        touch(t.path(), "Road to Vostok/RTV.exe", 5000);
        touch(t.path(), "Road to Vostok/Config.exe", 50);
        let r = scan(t.path(), "Road to Vostok");
        assert_eq!(r.chosen.as_ref().unwrap().file_name(), "RTV.exe");
    }

    #[test]
    fn installer_only_and_empty_folders_are_reported() {
        let t = tempfile::tempdir().unwrap();
        touch(t.path(), "Boxed Game/setup.exe", 5000);
        fs::create_dir_all(t.path().join("Empty Game")).unwrap();
        assert_eq!(scan(t.path(), "Boxed Game").status, ScanStatus::InstallerOnly);
        assert_eq!(scan(t.path(), "Empty Game").status, ScanStatus::NoExecutable);
    }

    #[test]
    fn lone_uninstaller_is_not_an_installer_only_folder() {
        let t = tempfile::tempdir().unwrap();
        touch(t.path(), "Old Game/unins000.exe", 5000);
        assert_eq!(scan(t.path(), "Old Game").status, ScanStatus::NoExecutable);
    }

    #[test]
    fn redist_folders_are_not_searched() {
        let t = tempfile::tempdir().unwrap();
        touch(t.path(), "Some Game/SomeGame.exe", 5000);
        touch(t.path(), "Some Game/_CommonRedist/DirectX/Tool.exe", 5000);
        let r = scan(t.path(), "Some Game");
        assert_eq!(r.candidates.len() + r.rejected_candidates.len(), 1);
    }

    #[test]
    fn variant_builds_do_not_lower_confidence() {
        let t = tempfile::tempdir().unwrap();
        touch(t.path(), "Alpha Game/AlphaGame.exe", 5000);
        touch(t.path(), "Alpha Game/AlphaGame_DX9.exe", 5000);
        let r = scan(t.path(), "Alpha Game");
        assert_eq!(r.chosen.as_ref().unwrap().file_name(), "AlphaGame.exe");
        assert_eq!(r.confidence, Confidence::High);
    }

    #[test]
    fn two_decimals_round_halves_up_like_dotnet() {
        assert_eq!(fmt2(0.725), "0.73");
        assert_eq!(fmt2(0.724), "0.72");
        assert_eq!(fmt2(1.0), "1.00");
        assert_eq!(fmt2(0.0), "0.00");
        assert_eq!(fmt2(0.995), "1.00");
        assert_eq!(fmt2(0.045), "0.05");
    }

    #[test]
    fn reasons_are_signed_and_rounded() {
        let mut c = ExeCandidate::new(PathBuf::from("a.exe"), "a.exe".into(), 0, 0);
        c.add(12.5, "x");
        c.add(-35.0, "y");
        c.add(0.01, "ignored");
        assert_eq!(c.reasons, vec!["+13 x", "-35 y"]);
    }
}
