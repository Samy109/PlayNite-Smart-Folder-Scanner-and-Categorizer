using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using SmartFolderScanner.Core;

namespace SmartFolderScanner
{
    public class SmartFolderScannerPlugin : LibraryPlugin
    {
        private static readonly ILogger Logger = LogManager.GetLogger();
        private const string MenuSection = "@Smart Folder Scanner";

        private SmartFolderScannerSettingsViewModel SettingsVm { get; }
        private SmartFolderScannerSettings Settings => SettingsVm.Settings;

        public override Guid Id { get; } = Guid.Parse("6b0c3f5e-2d1a-4b8e-9f37-a51c0e4d8b21");
        public override string Name => "Smart Folder Scanner";
        public override string LibraryIcon => Path.Combine(Path.GetDirectoryName(GetType().Assembly.Location), "icon.png");

        public SmartFolderScannerPlugin(IPlayniteAPI api) : base(api)
        {
            SettingsVm = new SmartFolderScannerSettingsViewModel(this);
            Properties = new LibraryPluginProperties { HasSettings = true };
        }

        public override ISettings GetSettings(bool firstRunSettings) => SettingsVm;

        public override UserControl GetSettingsView(bool firstRunView) => new SmartFolderScannerSettingsView { DataContext = SettingsVm };

        private ScanOptions Options => new ScanOptions { MaxDepth = Math.Max(1, Settings.MaxScanDepth) };

        private static string GameIdFor(string folder) => Path.GetFullPath(folder).TrimEnd('\\', '/').ToLowerInvariant();

        // ------------------------------------------------------------------ library import

        public override IEnumerable<GameMetadata> GetGames(LibraryGetGamesArgs args)
        {
            var games = new List<GameMetadata>();
            var roots = (Settings.ScanFolders ?? new List<string>()).Where(Directory.Exists).ToList();
            if (roots.Count == 0)
            {
                return games;
            }

            var existing = PlayniteApi.Database.Games.Where(g => g.PluginId == Id && !string.IsNullOrEmpty(g.GameId))
                .GroupBy(g => g.GameId).ToDictionary(g => g.Key, g => g.First());
            var ignored = SmartFolderScannerSettings.SplitList(Settings.IgnoredFolders);
            var seen = new HashSet<string>();
            var skipped = new List<string>();
            var lowConfidence = new List<string>();
            var added = 0;

            using (var steam = new SteamStore())
            {
                foreach (var root in roots)
                {
                    foreach (var folder in FolderScanner.GameFolders(root, ignored))
                    {
                        if (args.CancelToken.IsCancellationRequested) return games;

                        var gameId = GameIdFor(folder);
                        seen.Add(gameId);

                        if (existing.TryGetValue(gameId, out var known))
                        {
                            // Already imported: never touch name/exe/artwork the user may have edited, just report it installed.
                            games.Add(new GameMetadata
                            {
                                GameId = gameId,
                                Name = known.Name,
                                InstallDirectory = folder,
                                IsInstalled = true
                            });
                            continue;
                        }

                        GameScanResult result;
                        try
                        {
                            result = ExecutableScanner.ScanGameFolder(folder, null, Options);
                        }
                        catch (Exception e)
                        {
                            Logger.Error(e, $"Failed to scan {folder}");
                            continue;
                        }

                        if (result.Status != ScanStatus.Ok)
                        {
                            skipped.Add($"{result.FolderName} ({(result.Status == ScanStatus.InstallerOnly ? "installer only" : "no executable")})");
                            Logger.Info($"Skipped {folder}: {result.Status}");
                            continue;
                        }

                        Logger.Info($"{result.Name}: picked {result.Chosen.RelativePath} [{result.Confidence}] " +
                                    $"{string.Join(", ", result.Chosen.Reasons)}; runner-up {result.RunnerUp?.ToString() ?? "none"}");
                        if (result.Confidence == Confidence.Low)
                        {
                            lowConfidence.Add($"{result.Name} -> {result.Chosen.RelativePath}");
                        }

                        games.Add(BuildMetadata(result, gameId, steam));
                        added++;
                    }
                }
            }

            if (Settings.MarkMissingUninstalled)
            {
                MarkMissingGames(existing.Values, seen);
            }

            if (added > 0 || skipped.Count > 0)
            {
                var sb = new StringBuilder($"Smart Folder Scanner: {added} new game(s) found.");
                if (skipped.Count > 0) sb.Append($" Skipped {skipped.Count}: {string.Join(", ", skipped.Take(8))}{(skipped.Count > 8 ? ", ..." : "")}.");
                if (lowConfidence.Count > 0) sb.Append($" Please double-check: {string.Join("; ", lowConfidence.Take(5))}.");
                PlayniteApi.Notifications.Add(new NotificationMessage("SmartFolderScanner_import", sb.ToString(), NotificationType.Info));
            }

            return games;
        }

        private void MarkMissingGames(IEnumerable<Game> existing, HashSet<string> seen)
        {
            var gone = existing.Where(g => g.IsInstalled && !seen.Contains(g.GameId) &&
                                           (string.IsNullOrEmpty(g.InstallDirectory) || !Directory.Exists(g.InstallDirectory))).ToList();
            if (gone.Count == 0) return;
            using (PlayniteApi.Database.BufferedUpdate())
            {
                foreach (var g in gone)
                {
                    g.IsInstalled = false;
                    PlayniteApi.Database.Games.Update(g);
                }
            }
        }

        private GameMetadata BuildMetadata(GameScanResult result, string gameId, SteamStore steam)
        {
            var meta = new GameMetadata
            {
                GameId = gameId,
                Name = result.Name,
                InstallDirectory = result.FolderPath,
                IsInstalled = true,
                GameActions = new List<GameAction> { PlayAction(result) },
                Platforms = new HashSet<MetadataProperty> { new MetadataSpecProperty("pc_windows") },
                Categories = new HashSet<MetadataProperty>(SmartFolderScannerSettings.SplitList(Settings.Categories).Select(c => new MetadataNameProperty(c)))
            };

            SteamAppInfo app = null;
            if (Settings.DownloadSteamArtwork || Settings.ImportSteamMetadata || Settings.AddGenresAsCategories || Settings.UseSteamName)
            {
                try
                {
                    app = steam.Find(result.Name, out var score);
                    Logger.Info(app == null
                        ? $"{result.Name}: no confident Steam match (best {score:0.00})"
                        : $"{result.Name}: Steam app {app.AppId} \"{app.Name}\" ({score:0.00})");
                }
                catch (Exception e)
                {
                    Logger.Warn(e, $"Steam lookup failed for {result.Name}");
                }
            }

            if (app != null)
            {
                ApplySteam(meta, app);
            }

            if (Settings.IconFromExe)
            {
                var icon = ExtractIcon(result.Chosen.FullPath);
                if (icon != null) meta.Icon = new MetadataFile(icon);
            }

            if (meta.Icon == null && app?.IconUrl != null)
            {
                meta.Icon = new MetadataFile(app.IconUrl);
            }

            return meta;
        }

        private void ApplySteam(GameMetadata meta, SteamAppInfo app)
        {
            if (Settings.UseSteamName && !string.IsNullOrWhiteSpace(app.Name))
            {
                meta.Name = CleanStoreName(app.Name);
            }

            if (Settings.DownloadSteamArtwork)
            {
                if (app.CoverUrl != null) meta.CoverImage = new MetadataFile(app.CoverUrl);
                if (app.BackgroundUrl != null) meta.BackgroundImage = new MetadataFile(app.BackgroundUrl);
            }

            if (Settings.ImportSteamMetadata)
            {
                if (!string.IsNullOrWhiteSpace(app.ShortDescription)) meta.Description = System.Net.WebUtility.HtmlDecode(app.ShortDescription);
                if (app.Developers.Count > 0) meta.Developers = Names(app.Developers);
                if (app.Publishers.Count > 0) meta.Publishers = Names(app.Publishers);
                if (app.Genres.Count > 0) meta.Genres = Names(app.Genres);
                if (app.ReleaseDate.HasValue) meta.ReleaseDate = new ReleaseDate(app.ReleaseDate.Value);
                meta.Links = new List<Link> { new Link("Steam", app.StoreUrl) };
            }

            if (Settings.AddGenresAsCategories)
            {
                foreach (var g in app.Genres) meta.Categories.Add(new MetadataNameProperty(g));
            }
        }

        private static HashSet<MetadataProperty> Names(IEnumerable<string> names) =>
            new HashSet<MetadataProperty>(names.Select(n => new MetadataNameProperty(System.Net.WebUtility.HtmlDecode(n).Trim())));

        // Drops (TM)/(R)/(C), symbols and emoji (emoji are surrogate pairs, which \p{So} alone does not match)
        public static string CleanStoreName(string name) =>
            Regex.Replace(name, @"[™®©]|\p{So}|[\uD800-\uDBFF][\uDC00-\uDFFF]|️", "").Trim();

        private static GameAction PlayAction(GameScanResult result)
        {
            var rel = result.Chosen.RelativePath;
            var relDir = Path.GetDirectoryName(rel);
            return new GameAction
            {
                Name = "Play",
                Type = GameActionType.File,
                Path = Path.Combine("{InstallDir}", rel),
                WorkingDir = string.IsNullOrEmpty(relDir) ? "{InstallDir}" : Path.Combine("{InstallDir}", relDir),
                IsPlayAction = true
            };
        }

        private string ExtractIcon(string exePath)
        {
            try
            {
                var dir = Path.Combine(GetPluginUserDataPath(), "icons");
                Directory.CreateDirectory(dir);
                string hash;
                using (var md5 = MD5.Create())
                {
                    hash = BitConverter.ToString(md5.ComputeHash(Encoding.UTF8.GetBytes(exePath.ToLowerInvariant()))).Replace("-", "");
                }

                var target = Path.Combine(dir, hash + ".png");
                using (var icon = Icon.ExtractAssociatedIcon(exePath))
                {
                    if (icon == null) return null;
                    using (var bmp = icon.ToBitmap())
                    {
                        bmp.Save(target, ImageFormat.Png);
                    }
                }

                return target;
            }
            catch (Exception e)
            {
                Logger.Warn(e, $"Could not extract icon from {exePath}");
                return null;
            }
        }

        // ------------------------------------------------------------------ menus

        public override IEnumerable<MainMenuItem> GetMainMenuItems(GetMainMenuItemsArgs args)
        {
            yield return new MainMenuItem
            {
                MenuSection = MenuSection,
                Description = "Preview scan (shows the executable picked for every folder)",
                Action = _ => PreviewScan()
            };
        }

        public override IEnumerable<GameMenuItem> GetGameMenuItems(GetGameMenuItemsArgs args)
        {
            var withDir = args.Games.Where(g => !string.IsNullOrEmpty(g.InstallDirectory)).ToList();
            if (withDir.Count == 0) yield break;

            yield return new GameMenuItem
            {
                MenuSection = "Smart Folder Scanner",
                Description = "Re-detect executable",
                Action = _ => RedetectExecutables(withDir)
            };
            yield return new GameMenuItem
            {
                MenuSection = "Smart Folder Scanner",
                Description = "Re-download Steam artwork",
                Action = _ => RedownloadArtwork(args.Games.ToList())
            };
        }

        private void PreviewScan()
        {
            var roots = (Settings.ScanFolders ?? new List<string>()).Where(Directory.Exists).ToList();
            if (roots.Count == 0)
            {
                PlayniteApi.Dialogs.ShowMessage("Add at least one game folder in the Smart Folder Scanner settings first.", Name);
                return;
            }

            var results = new List<GameScanResult>();
            var ignored = SmartFolderScannerSettings.SplitList(Settings.IgnoredFolders);
            PlayniteApi.Dialogs.ActivateGlobalProgress(p =>
            {
                var folders = roots.SelectMany(r => FolderScanner.GameFolders(r, ignored)).ToList();
                p.ProgressMaxValue = folders.Count;
                foreach (var f in folders)
                {
                    if (p.CancelToken.IsCancellationRequested) break;
                    p.Text = "Scanning " + Path.GetFileName(f);
                    try { results.Add(ExecutableScanner.ScanGameFolder(f, null, Options)); }
                    catch (Exception e) { Logger.Error(e, $"Failed to scan {f}"); }
                    p.CurrentProgressValue++;
                }
            }, new GlobalProgressOptions("Smart Folder Scanner: scanning...", true) { IsIndeterminate = false });

            PreviewWindow.Show(PlayniteApi, results);
        }

        private void RedetectExecutables(List<Game> games)
        {
            var changed = new List<string>();
            var failed = new List<string>();
            PlayniteApi.Dialogs.ActivateGlobalProgress(p =>
            {
                foreach (var g in games)
                {
                    if (!Directory.Exists(g.InstallDirectory)) { failed.Add(g.Name); continue; }
                    var r = ExecutableScanner.ScanGameFolder(g.InstallDirectory, g.Name, Options);
                    if (r.Status != ScanStatus.Ok) { failed.Add(g.Name); continue; }

                    var actions = g.GameActions?.Where(a => !a.IsPlayAction).ToList() ?? new List<GameAction>();
                    actions.Insert(0, PlayAction(r));
                    g.GameActions = new System.Collections.ObjectModel.ObservableCollection<GameAction>(actions);
                    PlayniteApi.Database.Games.Update(g);
                    changed.Add($"{g.Name} -> {r.Chosen.RelativePath} [{r.Confidence}]");
                }
            }, new GlobalProgressOptions("Smart Folder Scanner: re-detecting executables...", false));

            var msg = changed.Count > 0 ? string.Join(Environment.NewLine, changed) : "Nothing changed.";
            if (failed.Count > 0) msg += Environment.NewLine + Environment.NewLine + "No executable found for: " + string.Join(", ", failed);
            PlayniteApi.Dialogs.ShowMessage(msg, Name);
        }

        private void RedownloadArtwork(List<Game> games)
        {
            var done = new List<string>();
            var missed = new List<string>();
            PlayniteApi.Dialogs.ActivateGlobalProgress(p =>
            {
                p.ProgressMaxValue = games.Count;
                using (var steam = new SteamStore())
                {
                    foreach (var g in games)
                    {
                        if (p.CancelToken.IsCancellationRequested) break;
                        p.Text = g.Name;
                        p.CurrentProgressValue++;
                        SteamAppInfo app = null;
                        try { app = steam.Find(g.Name, out _); } catch (Exception e) { Logger.Warn(e, $"Steam lookup failed for {g.Name}"); }
                        if (app == null) { missed.Add(g.Name); continue; }

                        var cover = DownloadIntoDb(steam, app.CoverUrl, g);
                        var bg = DownloadIntoDb(steam, app.BackgroundUrl, g);
                        if (cover != null) { RemoveDbFile(g.CoverImage); g.CoverImage = cover; }
                        if (bg != null) { RemoveDbFile(g.BackgroundImage); g.BackgroundImage = bg; }
                        if (cover != null || bg != null)
                        {
                            PlayniteApi.Database.Games.Update(g);
                            done.Add(g.Name);
                        }
                        else
                        {
                            missed.Add(g.Name);
                        }
                    }
                }
            }, new GlobalProgressOptions("Smart Folder Scanner: downloading Steam artwork...", true) { IsIndeterminate = false });

            var msg = $"Updated artwork for {done.Count} game(s).";
            if (missed.Count > 0) msg += Environment.NewLine + "No confident Steam match for: " + string.Join(", ", missed);
            PlayniteApi.Dialogs.ShowMessage(msg, Name);
        }

        private string DownloadIntoDb(SteamStore steam, string url, Game game)
        {
            if (string.IsNullOrEmpty(url)) return null;
            var ext = Path.GetExtension(new Uri(url).AbsolutePath);
            var tmp = Path.Combine(Path.GetTempPath(), "sfs_" + Guid.NewGuid().ToString("N") + (string.IsNullOrEmpty(ext) ? ".jpg" : ext));
            try
            {
                return steam.Download(url, tmp) ? PlayniteApi.Database.AddFile(tmp, game.Id) : null;
            }
            finally
            {
                try { File.Delete(tmp); } catch (Exception) { }
            }
        }

        private void RemoveDbFile(string id)
        {
            if (string.IsNullOrEmpty(id) || id.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
            try { PlayniteApi.Database.RemoveFile(id); } catch (Exception e) { Logger.Warn(e, $"Could not remove old file {id}"); }
        }
    }
}
