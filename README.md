# Smart Folder Scanner

A Playnite library plugin that imports every game in a folder, with:

- **One correct executable per game.** Every `.exe` in the game folder is scored, and the plugin picks the best one. It drops redists, crash handlers, uninstallers, mod loaders and anti-cheat installers. It understands engine layouts: Unity's `X.exe` next to `X_Data`, and Unreal's root launcher instead of the deep `-Win64-Shipping.exe`. It penalizes launchers, config tools, editors, dedicated servers, 32-bit builds when a 64-bit one exists, and render variants (`_DX9`, `_fpb`). It also matches names the way games really name their exes (`TS4` = The Sims 4, `RTV` = Road to Vostok, `SupremeRulerCW`, `wic`).
- **The folder name is the game name.** It strips repack, scene and version noise (`[FitGirl Repack]`, `by Igruha`, `GOG`, `v1.2.3`, `-CODEX`) and nothing else.
- **Steam artwork and metadata.** Cover (600x900 library capsule), background (library hero) and optionally the description, genres, developers, publishers and release date. These come from Steam's keyless store APIs. Only a confident name match is used, so you won't get demos, soundtracks or sequels. Plural/singular differences and "Title: Subtitle" store names are handled. When a game has no official Steam genres, its genre-named user tags are used. Games that got no match, or no genres, are retried once whenever the matcher improves.
- **Descriptive categories.** Each game gets up to 6 categories from its most-voted Steam user tags ("World War II, Wargame, Tanks", "Base Building, Automation, Colony Sim"). Filler tags like Singleplayer, Atmospheric or Great Soundtrack are skipped. Games that aren't on Steam get IGDB genres and themes through Playnite's built-in IGDB plugin (no API key). The full Steam tag list goes into Playnite's Tags field. You can also add fixed categories for every game. A refresh only replaces categories the plugin set itself, never yours.
- **Non-Steam games** get their cover, background, description and details from IGDB.
- **Files are unblocked.** Windows' downloaded-file mark (Mark of the Web) is removed from every file in each game folder on import, and again on each Playnite start for games you've re-downloaded or patched. Games start without the "Do you want to run this file?" prompt. You can turn this off in settings.
- **Installer-only folders are skipped** and reported, so they don't get imported as broken games.

## Usage

1. Install the `.pext` (drag it onto Playnite) and restart Playnite.
2. Add-ons > Extension settings > Libraries > Smart Folder Scanner: add your game folder(s).
3. **Main menu > Extensions > Smart Folder Scanner > Preview scan** shows the exe picked for every folder, its confidence, the runner-up and the scoring reasons. It doesn't import anything.
4. New folders are imported automatically every time Playnite starts. You don't need a library update. To import right away, use **Main menu > Extensions > Smart Folder Scanner > Import new games now**. A normal library update also works. Every import runs in a progress window that shows each game, what step it's on (detecting the exe, Steam lookup, downloading artwork) and the real percentage.
5. If a later version of the scanner picks a better exe for a game, the play action is corrected on startup. That only happens if you haven't changed the action yourself; your manual edits always stick.

Right-click a game > Smart Folder Scanner gives you:
- **Re-detect executable**: re-runs the scanner and replaces the play action.
- **Re-download Steam artwork**: re-fetches the cover and background.

## Build

The engine (exe scoring, name cleaning, Steam matching, categories, unblocking) is Rust, in `rust/`. Playnite only loads
.NET extensions, so `src/SmartFolderScanner` is a thin C# shim: it keeps the Playnite side (settings, menus, library
import, database writes) and starts `smart-folder-scanner.exe serve`, a long-lived process it talks JSON to.

```
dotnet build src/SmartFolderScanner -c Release
%LOCALAPPDATA%\Playnite\Toolbox.exe pack src\SmartFolderScanner\bin\Release dist
```

The `dotnet build` runs `cargo build --release` for you and copies `smart-folder-scanner.exe` next to the extension.
Targets .NET Framework 4.6.2 with PlayniteSDK 6.18 and a stable Rust toolchain.

### Checked against the C# it replaced

The original C# core was run beside the Rust engine on the same inputs: 1,512 folder names, 306 name pairs, 140 Steam
result lists, 120 category lists, and 70 fake game folders (including real Windows executables, 32- and 64-bit,
console and GUI), comparing every score and reason. The outputs are identical (`rust/examples/diff.rs`).

### Standalone app and command line

`rust/` also builds the same engine as a standalone egui app (run `smart-folder-scanner.exe` with no arguments) and a JSON
command line (`scan`, `scan-folder`, `folders`, `clean-name`, `steam`, `steam-app`, `categories`, `unblock`, `download`;
see `rust/src/cli.rs`). Tests: `cargo test --lib` in `rust/`.
