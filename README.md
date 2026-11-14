# Smart Folder Scanner

A Playnite library plugin that imports every game in a folder, with:

- **One correct executable per game.** Every `.exe` in the game folder is scored, and the plugin picks the best one. It drops redists, crash handlers, uninstallers, mod loaders and anti-cheat installers. It understands engine layouts: Unity's `X.exe` next to `X_Data`, and Unreal's root launcher instead of the deep `-Win64-Shipping.exe`. It penalizes launchers, config tools, editors, dedicated servers, 32-bit builds when a 64-bit one exists, and render variants (`_DX9`, `_fpb`). It also matches names the way games really name their exes (`TS4` = The Sims 4, `RTV` = Road to Vostok, `SupremeRulerCW`, `wic`).
- **The folder name is the game name.** It strips repack, scene and version noise (`[FitGirl Repack]`, `by Igruha`, `GOG`, `v1.2.3`, `-CODEX`) and nothing else.
- **Steam artwork and metadata.** Cover (600x900 library capsule), background (library hero) and optionally the description, genres, developers, publishers and release date. These come from Steam's keyless store APIs. Only a confident name match is used, so you won't get demos, soundtracks or sequels. Plural/singular differences and "Title: Subtitle" store names are handled. When a game has no official Steam genres, its genre-named user tags are used. Games that got no match, or no genres, are retried once whenever the matcher improves.
- **Categories.** Each game gets its Steam genres as categories (Strategy, Simulation, ...). You can also give every imported game extra fixed categories (none by default). Turning the genre option on applies it once to games already in the library.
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

```
dotnet build src/SmartFolderScanner -c Release
%LOCALAPPDATA%\Playnite\Toolbox.exe pack src\SmartFolderScanner\bin\Release dist
```

Targets .NET Framework 4.6.2 with PlayniteSDK 6.18. Everything in `src/SmartFolderScanner/Core` is plain C# with no Playnite dependency.
