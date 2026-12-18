//! Standalone egui front end: scan library folders, inspect why each executable was chosen, look games up on
//! Steam and unblock downloaded files. The state and background-work logic is separate from the drawing code
//! so it can be tested without opening a window.

use crate::exe_scanner::{Confidence, GameScanResult, ScanOptions, ScanStatus};
use crate::folder_scanner::scan_root;
use crate::settings::{split_list, Settings};
use crate::steam_store::{SteamAppInfo, SteamStore};
use crate::{categories, unblock};
use eframe::egui;
use std::path::PathBuf;
use std::sync::mpsc::{channel, Receiver, Sender};

pub enum Job {
    Scan(Vec<GameScanResult>),
    Steam { folder: PathBuf, app: Box<Option<SteamAppInfo>>, score: f64 },
    Unblocked { folder: PathBuf, result: unblock::UnblockResult },
}

/// Everything the window shows, independent of egui.
pub struct State {
    pub settings: Settings,
    pub results: Vec<GameScanResult>,
    pub selected: Option<usize>,
    pub steam: std::collections::HashMap<PathBuf, (Option<SteamAppInfo>, f64)>,
    pub status: String,
    pub busy: bool,
    tx: Sender<Job>,
    rx: Receiver<Job>,
}

impl State {
    pub fn new(settings: Settings) -> Self {
        let (tx, rx) = channel();
        State {
            settings,
            results: Vec::new(),
            selected: None,
            steam: Default::default(),
            status: "Add a library folder, then press Scan.".into(),
            busy: false,
            tx,
            rx,
        }
    }

    pub fn start_scan(&mut self) {
        let errors = self.settings.verify();
        if !errors.is_empty() {
            self.status = errors.join("  |  ");
            return;
        }
        if self.settings.scan_folders.is_empty() {
            self.status = "Add a library folder first.".into();
            return;
        }
        self.busy = true;
        self.status = "Scanning...".into();
        let roots = self.settings.scan_folders.clone();
        let ignored = split_list(&self.settings.ignored_folders);
        let options = ScanOptions { max_depth: self.settings.max_scan_depth, ..Default::default() };
        let tx = self.tx.clone();
        std::thread::spawn(move || {
            let mut all = Vec::new();
            for root in roots {
                all.extend(scan_root(std::path::Path::new(&root), &ignored, &options));
            }
            let _ = tx.send(Job::Scan(all));
        });
    }

    pub fn start_steam(&mut self, index: usize) {
        let Some(r) = self.results.get(index) else { return };
        let (folder, name) = (r.folder_path.clone(), r.name.clone());
        self.busy = true;
        self.status = format!("Looking up '{name}' on Steam...");
        let tx = self.tx.clone();
        std::thread::spawn(move || {
            let (app, score) = SteamStore::new().find(&name);
            let _ = tx.send(Job::Steam { folder, app: Box::new(app), score });
        });
    }

    pub fn start_unblock(&mut self, index: usize) {
        let Some(r) = self.results.get(index) else { return };
        let folder = r.folder_path.clone();
        self.busy = true;
        self.status = format!("Unblocking files in {}...", folder.display());
        let tx = self.tx.clone();
        std::thread::spawn(move || {
            let result = unblock::unblock_folder(&folder);
            let _ = tx.send(Job::Unblocked { folder, result });
        });
    }

    /// Applies finished background work. Returns true if anything changed.
    pub fn poll(&mut self) -> bool {
        let mut changed = false;
        while let Ok(job) = self.rx.try_recv() {
            changed = true;
            self.busy = false;
            match job {
                Job::Scan(results) => {
                    let ok = results.iter().filter(|r| r.status == ScanStatus::Ok).count();
                    self.status = format!("{} folders scanned, {ok} with an executable.", results.len());
                    self.results = results;
                    self.selected = None;
                }
                Job::Steam { folder, app, score } => {
                    let app = *app;
                    self.status = match &app {
                        Some(a) => format!("Matched '{}' (score {score:.2}).", a.name),
                        None => format!("No confident Steam match (best score {score:.2})."),
                    };
                    self.steam.insert(folder, (app, score));
                }
                Job::Unblocked { folder, result } => {
                    self.status = format!(
                        "{}: {} files checked, {} unblocked, {} failed.",
                        folder.display(),
                        result.files_checked,
                        result.unblocked,
                        result.failed
                    );
                }
            }
        }
        changed
    }

    /// Categories for a game from its Steam tags plus the fixed ones from settings.
    pub fn categories_for(&self, folder: &std::path::Path) -> Vec<String> {
        let mut cats = split_list(&self.settings.categories);
        if self.settings.descriptive_categories {
            if let Some((Some(app), _)) = self.steam.get(folder) {
                for c in categories::build(&app.tags, self.settings.max_categories) {
                    if !cats.iter().any(|x| x.eq_ignore_ascii_case(&c)) {
                        cats.push(c);
                    }
                }
            }
        }
        cats
    }
}

fn confidence_text(c: Confidence) -> &'static str {
    match c {
        Confidence::None => "-",
        Confidence::Low => "Low",
        Confidence::Medium => "Medium",
        Confidence::High => "High",
    }
}

fn confidence_color(c: Confidence) -> egui::Color32 {
    match c {
        Confidence::High => egui::Color32::from_rgb(90, 190, 110),
        Confidence::Medium => egui::Color32::from_rgb(220, 180, 70),
        Confidence::Low => egui::Color32::from_rgb(225, 110, 90),
        Confidence::None => egui::Color32::GRAY,
    }
}

pub struct App {
    pub state: State,
}

impl App {
    pub fn new(_cc: &eframe::CreationContext<'_>) -> Self {
        App { state: State::new(Settings::load()) }
    }

    fn save_settings(&mut self) {
        if let Err(e) = self.state.settings.save() {
            self.state.status = format!("Could not save settings: {e}");
        }
    }

    fn side_panel(&mut self, ui: &mut egui::Ui) {
        ui.heading("Library folders");
        let mut remove = None;
        for (i, f) in self.state.settings.scan_folders.iter().enumerate() {
            ui.horizontal(|ui| {
                if ui.small_button("x").clicked() {
                    remove = Some(i);
                }
                ui.label(f);
            });
        }
        if let Some(i) = remove {
            self.state.settings.scan_folders.remove(i);
            self.save_settings();
        }
        if ui.button("Add folder...").clicked() {
            if let Some(dir) = rfd::FileDialog::new().pick_folder() {
                let dir = dir.to_string_lossy().into_owned();
                if !self.state.settings.scan_folders.iter().any(|f| f.eq_ignore_ascii_case(&dir)) {
                    self.state.settings.scan_folders.push(dir);
                    self.save_settings();
                }
            }
        }

        ui.separator();
        let s = &mut self.state.settings;
        let mut dirty = false;
        ui.label("Ignored folder names (comma separated)");
        dirty |= ui.text_edit_singleline(&mut s.ignored_folders).changed();
        ui.label("Categories for every game");
        dirty |= ui.text_edit_singleline(&mut s.categories).changed();
        dirty |= ui.add(egui::Slider::new(&mut s.max_scan_depth, 1..=12).text("scan depth")).changed();
        dirty |= ui.add(egui::Slider::new(&mut s.max_categories, 1..=20).text("categories per game")).changed();
        dirty |= ui.checkbox(&mut s.descriptive_categories, "Descriptive categories from Steam tags").changed();
        dirty |= ui.checkbox(&mut s.unblock_files, "Unblock downloaded files").changed();
        if dirty {
            self.save_settings();
        }

        ui.separator();
        ui.add_enabled_ui(!self.state.busy, |ui| {
            if ui.button("Scan").clicked() {
                self.state.start_scan();
            }
        });
    }

    fn results_table(&mut self, ui: &mut egui::Ui) {
        egui::ScrollArea::vertical().id_salt("results").max_height(ui.available_height() * 0.55).show(ui, |ui| {
            egui::Grid::new("results_grid").striped(true).num_columns(4).show(ui, |ui| {
                ui.strong("Game");
                ui.strong("Executable");
                ui.strong("Confidence");
                ui.strong("Status");
                ui.end_row();
                for i in 0..self.state.results.len() {
                    let r = &self.state.results[i];
                    let selected = self.state.selected == Some(i);
                    if ui.selectable_label(selected, &r.name).clicked() {
                        self.state.selected = Some(i);
                    }
                    ui.label(r.chosen.as_ref().map(|c| c.relative_path.as_str()).unwrap_or("-"));
                    ui.colored_label(confidence_color(r.confidence), confidence_text(r.confidence));
                    ui.label(match r.status {
                        ScanStatus::Ok => "OK",
                        ScanStatus::NoExecutable => "No executable",
                        ScanStatus::InstallerOnly => "Installer only",
                    });
                    ui.end_row();
                }
            });
        });
    }

    fn details(&mut self, ui: &mut egui::Ui) {
        let Some(i) = self.state.selected else {
            ui.label("Select a game to see how its executable was chosen.");
            return;
        };
        let Some(r) = self.state.results.get(i).cloned() else { return };
        ui.heading(&r.name);
        ui.label(format!("Folder: {}", r.folder_path.display()));
        ui.horizontal(|ui| {
            ui.add_enabled_ui(!self.state.busy, |ui| {
                if ui.button("Look up on Steam").clicked() {
                    self.state.start_steam(i);
                }
                if ui.button("Unblock files").clicked() {
                    self.state.start_unblock(i);
                }
            });
        });
        if let Some((Some(app), score)) = self.state.steam.get(&r.folder_path) {
            ui.label(format!("Steam: {} (app {}, match {score:.2})", app.name, app.app_id));
            if !app.genres.is_empty() {
                ui.label(format!("Genres: {}", app.genres.join(", ")));
            }
            let cats = self.state.categories_for(&r.folder_path);
            if !cats.is_empty() {
                ui.label(format!("Categories: {}", cats.join(", ")));
            }
        }
        ui.separator();
        egui::ScrollArea::vertical().id_salt("details").show(ui, |ui| {
            if let Some(chosen) = &r.chosen {
                ui.strong(format!("Chosen: {} ({:.0})", chosen.relative_path, chosen.score));
                for reason in &chosen.reasons {
                    ui.label(format!("   {reason}"));
                }
            }
            if let Some(ru) = r.runner_up() {
                ui.add_space(6.0);
                ui.strong(format!("Runner-up: {} ({:.0})", ru.relative_path, ru.score));
                for reason in &ru.reasons {
                    ui.label(format!("   {reason}"));
                }
            }
            if !r.rejected_candidates.is_empty() {
                ui.add_space(6.0);
                ui.strong("Rejected");
                for c in &r.rejected_candidates {
                    ui.label(format!("   {} - {}", c.relative_path, c.reject_reason));
                }
            }
        });
    }
}

impl eframe::App for App {
    fn update(&mut self, ctx: &egui::Context, _frame: &mut eframe::Frame) {
        if self.state.poll() || self.state.busy {
            ctx.request_repaint_after(std::time::Duration::from_millis(100));
        }

        egui::SidePanel::left("settings").min_width(260.0).show(ctx, |ui| self.side_panel(ui));
        egui::TopBottomPanel::bottom("status").show(ctx, |ui| {
            ui.horizontal(|ui| {
                if self.state.busy {
                    ui.spinner();
                }
                ui.label(&self.state.status);
            });
        });
        egui::CentralPanel::default().show(ctx, |ui| {
            self.results_table(ui);
            ui.separator();
            self.details(ui);
        });
    }
}

pub fn run() -> eframe::Result {
    let options = eframe::NativeOptions {
        viewport: egui::ViewportBuilder::default().with_inner_size([1100.0, 700.0]).with_title("Smart Folder Scanner"),
        ..Default::default()
    };
    eframe::run_native("Smart Folder Scanner", options, Box::new(|cc| Ok(Box::new(App::new(cc)))))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{Duration, Instant};

    fn wait_for(state: &mut State) {
        let end = Instant::now() + Duration::from_secs(10);
        while Instant::now() < end {
            if state.poll() {
                return;
            }
            std::thread::sleep(Duration::from_millis(20));
        }
        panic!("background job never finished");
    }

    #[test]
    fn scan_job_fills_results() {
        let t = tempfile::tempdir().unwrap();
        let game = t.path().join("Half Sword");
        std::fs::create_dir_all(&game).unwrap();
        std::fs::write(game.join("HalfSword.exe"), vec![0u8; 4096]).unwrap();

        let mut state = State::new(Settings {
            scan_folders: vec![t.path().to_string_lossy().into_owned()],
            ..Default::default()
        });
        state.start_scan();
        assert!(state.busy);
        wait_for(&mut state);
        assert!(!state.busy);
        assert_eq!(state.results.len(), 1);
        assert_eq!(state.results[0].name, "Half Sword");
        assert!(state.status.contains("1 folders scanned"));
    }

    #[test]
    fn invalid_settings_do_not_start_a_scan() {
        let mut state = State::new(Settings { scan_folders: vec!["Z:/not/here".into()], ..Default::default() });
        state.start_scan();
        assert!(!state.busy);
        assert!(state.status.contains("does not exist"));
    }

    #[test]
    fn categories_combine_fixed_and_steam_tags() {
        let mut state = State::new(Settings { categories: "Favourites".into(), max_categories: 2, ..Default::default() });
        let folder = PathBuf::from("D:/Games/X");
        let app = SteamAppInfo { tags: vec!["Singleplayer".into(), "Wargame".into(), "Tanks".into(), "RTS".into()], ..Default::default() };
        state.steam.insert(folder.clone(), (Some(app), 1.0));
        assert_eq!(state.categories_for(&folder), vec!["Favourites", "Wargame", "Tanks"]);
    }
}
