# Smart Folder Scanner and Categorizer for Playnite

Point Playnite at a folder of games and get a clean, finished library: the right executable for every game, a proper
name, Steam artwork and details, descriptive categories, and no "Do you want to run this file?" prompts.

Built for the pile of repacks, GOG installers and hand-copied folders that no launcher knows about.

## What it does

- **Picks the one correct executable per game.** Every `.exe` in a game folder is scored and the best one wins.
  Redists, crash handlers, uninstallers, mod loaders and anti-cheat installers are dropped. It understands engine
  layouts (Unity's `X.exe` beside `X_Data`, Unreal's root launcher instead of the deep `-Win64-Shipping.exe`), and
  penalises launchers, config tools, editors, dedicated servers, 32-bit builds when a 64-bit one exists, and render
  variants like `_DX9`. It also matches the way games really name their executables: `TS4` is The Sims 4, `RTV` is
  Road to Vostok, `SupremeRulerCW`, `wic`.
- **Uses the folder name as the game name**, stripping only release noise: `[FitGirl Repack]`, `by Igruha`, `GOG`,
  `v1.2.3`, `-CODEX`.
- **Adds Steam artwork and details.** Cover, background, and optionally description, genres, developers, publishers and
  release date, from Steam's keyless store APIs. Only a confident name match is used, so you do not get demos,
  soundtracks or sequels.
- **Categorises by what the game is.** Up to six categories from the most-voted Steam user tags, such as
  "World War II, Wargame, Tanks" or "Base Building, Automation, Colony Sim". Filler tags (Singleplayer, Atmospheric,
  Great Soundtrack...) are skipped. Games that are not on Steam get IGDB genres and themes through Playnite's built-in
  IGDB plugin, no API key. Categories you set yourself are never overwritten.
- **Unblocks downloaded files.** Removes Windows' Mark of the Web from every file in each game folder, on import and
  again on each Playnite start.
- **Skips installer-only folders** and tells you, so you do not get broken games.

## Using it

1. Install the extension: drag the `.pext` onto Playnite and restart it, or build it yourself (below).
2. **Add-ons > Extension settings > Libraries > Smart Folder Scanner**: add your game folders. Each sub-folder is one game.
3. **Main menu > Extensions > Smart Folder Scanner > Preview scan** shows the executable picked for every folder, how
   confident it is, the runner-up and the scoring reasons. It imports nothing.
4. New folders are imported automatically on every Playnite start. To import right now, use **Import new games now**, or
   run a normal library update. A progress window shows each game and its step.
5. If a newer version of the scanner picks a better executable, the play action is corrected on startup, but only if you
   have not changed it yourself.

Right-click a game, then Smart Folder Scanner: **Re-detect executable** and **Re-download Steam artwork**.

## How it is built

The engine is written in **Rust** (`rust/`): executable scoring, name cleaning, Steam search and matching, category
building and unblocking. Playnite only loads .NET extensions, so `src/SmartFolderScanner` is a thin **C# shim** that keeps
the Playnite side (settings, menus, library import, database writes) and starts `smart-folder-scanner.exe serve`, one
long-lived process it talks JSON to. The engine also builds as:

- a **standalone app** (run `smart-folder-scanner.exe` with no arguments) to preview a scan, look games up on Steam and
  unblock folders, and
- a **JSON command line** (`scan`, `scan-folder`, `folders`, `clean-name`, `steam`, `steam-app`, `categories`,
  `unblock`, `download`; see `rust/src/cli.rs`).

### Build

Requirements: a stable Rust toolchain, the .NET SDK, and Playnite installed (for `Toolbox.exe`).

```
dotnet build src/SmartFolderScanner -c Release
%LOCALAPPDATA%\Playnite\Toolbox.exe pack src\SmartFolderScanner\bin\Release dist
```

`dotnet build` runs `cargo build --release` for you and puts `smart-folder-scanner.exe` beside the extension. The
extension targets .NET Framework 4.6.2 and PlayniteSDK 6.18.

### Tests

```
cd rust
cargo test --lib
```

The Rust engine replaced an earlier all-C# implementation. To prove the port behaves the same, the original C# was run
beside the Rust on identical inputs: 1,512 folder names, 306 name pairs, 140 Steam result lists, 120 category lists, and
70 game folders (including real 32- and 64-bit, GUI and console Windows executables). Every score and reason is
identical (`rust/examples/diff.rs`).

## Notes

- Windows only. The unblocking step and executable reading are Windows features, and Playnite is where this runs.
- Steam lookups use public, keyless endpoints and are throttled and retried politely. Nothing is sent except game names
  and Steam app ids.
