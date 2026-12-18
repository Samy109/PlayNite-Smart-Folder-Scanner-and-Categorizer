//! `smart-folder-scanner` with no arguments opens the app; with a command it prints JSON (see `cli`).
#![cfg_attr(all(windows, not(debug_assertions)), windows_subsystem = "windows")]

fn main() {
    attach_parent_console();
    let args: Vec<String> = std::env::args().skip(1).collect();
    if args.is_empty() {
        if let Err(e) = smart_folder_scanner::gui::run() {
            eprintln!("could not start the window: {e}");
            std::process::exit(1);
        }
    } else {
        std::process::exit(smart_folder_scanner::cli::main_with(&args));
    }
}

/// A windowed program has no console of its own; when started from a terminal, borrow that terminal for `--help`,
/// `--version` and the command line so their output still shows.
#[cfg(windows)]
fn attach_parent_console() {
    #[link(name = "kernel32")]
    extern "system" {
        fn AttachConsole(process_id: u32) -> i32;
    }
    // ATTACH_PARENT_PROCESS. Fails harmlessly when there is no parent console (a shortcut, Playnite, a pipe).
    unsafe {
        AttachConsole(u32::MAX);
    }
}

#[cfg(not(windows))]
fn attach_parent_console() {}
