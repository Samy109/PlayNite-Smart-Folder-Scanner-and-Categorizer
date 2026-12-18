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
using System.Threading;
using System.Threading.Tasks;
using Playnite.SDK;
using Playnite.SDK.Data;
using Playnite.SDK.Events;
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

        /// <summary>The Rust engine is one long-lived process for the whole Playnite session; end it with Playnite.</summary>
        public override void OnApplicationStopped(OnApplicationStoppedEventArgs args)
        {
            RustEngine.Shutdown();
        }

        public override ISettings GetSettings(bool firstRunSettings) => SettingsVm;

        public override UserControl GetSettingsView(bool firstRunView) => new SmartFolderScannerSettingsView { DataContext = SettingsVm };

        private ScanOptions Options => new ScanOptions { MaxDepth = Math.Max(1, Settings.MaxScanDepth) };

        private static string GameIdFor(string folder) => Path.GetFullPath(folder).TrimEnd('\\', '/').ToLowerInvariant();

        // ------------------------------------------------------------------ library import

        /// <summary>1 while an import is running; a second request (startup vs library update) is simply skipped.</summary>
        private int importRunning;

        /// <summary>Progress units per game: detect exe, Steam lookup, download artwork + add to library.</summary>
        private const int StepsPerGame = 3;

        private sealed class ScanSummary
        {
            public int Added;
            public bool Cancelled;
            public List<string> AddedNames = new List<string>();
            public List<string> Skipped = new List<string>();
            public List<string> LowConfidence = new List<string>();

            public string Text()
            {
                var sb = new StringBuilder($"Smart Folder Scanner: imported {Added} new game(s){(Cancelled ? " (cancelled)" : "")}.");
                if (Skipped.Count > 0) sb.Append($" Skipped {Skipped.Count}: {string.Join(", ", Skipped.Take(8))}{(Skipped.Count > 8 ? ", ..." : "")}.");
                if (LowConfidence.Count > 0) sb.Append($" Please double-check: {string.Join("; ", LowConfidence.Take(5))}.");
                return sb.ToString();
            }
        }

        private sealed class ImportPlan
        {
            public Dictionary<string, Game> Existing;
            public HashSet<string> Seen = new HashSet<string>();
            public List<KeyValuePair<string, string>> NewFolders = new List<KeyValuePair<string, string>>(); // gameId, folder
        }

        private ImportPlan MakePlan()
        {
            var plan = new ImportPlan
            {
                Existing = PlayniteApi.Database.Games.Where(g => g.PluginId == Id && !string.IsNullOrEmpty(g.GameId))
                    .GroupBy(g => g.GameId).ToDictionary(g => g.Key, g => g.First())
            };
            var roots = (Settings.ScanFolders ?? new List<string>()).Where(Directory.Exists).ToList();
            var ignored = SmartFolderScannerSettings.SplitList(Settings.IgnoredFolders);
            foreach (var folder in roots.SelectMany(r => FolderScanner.GameFolders(r, ignored)))
            {
                var gameId = GameIdFor(folder);
                if (!plan.Seen.Add(gameId)) continue;
                if (!plan.Existing.ContainsKey(gameId)) plan.NewFolders.Add(new KeyValuePair<string, string>(gameId, folder));
            }

            return plan;
        }

        /// <summary>Playnite's own library update: new folders are imported through the progress window, known ones are reported installed.</summary>
        public override IEnumerable<GameMetadata> GetGames(LibraryGetGamesArgs args)
        {
            var plan = MakePlan();
            if (plan.NewFolders.Count > 0)
            {
                ScanSummary summary = null;
                PlayniteApi.MainView.UIDispatcher.Invoke(new Action(() => summary = RunImport()));
                Notify(summary);
            }

            // Already-imported games: never touch name/exe/artwork the user may have edited, just report them installed.
            return plan.Existing.Values
                .Where(g => plan.Seen.Contains(g.GameId))
                .Select(g => new GameMetadata { GameId = g.GameId, Name = g.Name, InstallDirectory = g.InstallDirectory, IsInstalled = true })
                .ToList();
        }

        /// <summary>Imports new folders on every start, without waiting for Playnite's (daily/manual) library update.</summary>
        public override void OnApplicationStarted(OnApplicationStartedEventArgs args)
        {
            if (!Settings.AutoImportOnStartup) return;
            PlayniteApi.MainView.UIDispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    Notify(RunImport());
                }
                catch (Exception e)
                {
                    Logger.Error(e, "Startup import failed");
                }

                try
                {
                    if (Settings.DescriptiveCategories && Settings.CategoryRulesApplied < CategoryRulesVersion) RefreshCategoriesWithProgress();
                }
                catch (Exception e)
                {
                    Logger.Error(e, "Updating categories failed");
                }

                Task.Run(() =>
                {
                    try { UnblockLibrary(); }
                    catch (Exception e) { Logger.Error(e, "Unblocking game files failed"); }

                    try { CorrectEarlierPicks(); }
                    catch (Exception e) { Logger.Error(e, "Re-checking earlier picks failed"); }

                    try { RetrySteamWhereMissing(); }
                    catch (Exception e) { Logger.Error(e, "Retrying Steam lookups failed"); }
                });
            }));
        }

        private void ImportNow()
        {
            var summary = RunImport();
            if (summary == null)
            {
                PlayniteApi.Dialogs.ShowMessage("An import is already running.", Name);
                return;
            }

            var msg = summary.Added == 0 && summary.Skipped.Count == 0 ? "No new game folders found." : summary.Text();
            if (summary.AddedNames.Count > 0) msg += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, summary.AddedNames);
            PlayniteApi.Dialogs.ShowMessage(msg, Name);
        }

        private void Notify(ScanSummary summary)
        {
            if (summary != null && summary.Added > 0)
            {
                PlayniteApi.Notifications.Add(new NotificationMessage("SmartFolderScanner_import", summary.Text(), NotificationType.Info));
            }
        }

        /// <summary>
        /// Imports every new folder behind a modal, determinate progress window. Must be called on the UI thread.
        /// Returns null when another import is already running.
        /// </summary>
        private ScanSummary RunImport()
        {
            if (Interlocked.CompareExchange(ref importRunning, 1, 0) != 0) return null;
            var summary = new ScanSummary();
            try
            {
                var plan = MakePlan();
                if (plan.NewFolders.Count > 0)
                {
                    PlayniteApi.Dialogs.ActivateGlobalProgress(
                        p => ImportFolders(plan, summary, p),
                        new GlobalProgressOptions("Smart Folder Scanner: preparing import...", true) { IsIndeterminate = false });
                }

                if (Settings.MarkMissingUninstalled)
                {
                    MarkMissingGames(plan.Existing.Values, plan.Seen);
                }
            }
            finally
            {
                Interlocked.Exchange(ref importRunning, 0);
            }

            return summary;
        }

        private void ImportFolders(ImportPlan plan, ScanSummary summary, GlobalProgressActionArgs p)
        {
            var total = plan.NewFolders.Count;
            p.IsIndeterminate = false;
            p.ProgressMaxValue = total * StepsPerGame;
            p.CurrentProgressValue = 0;

            var newPicks = new Dictionary<string, string>();
            try
            {
                ImportFoldersCore(plan, summary, p, total, newPicks);
            }
            finally
            {
                RecordPicks(newPicks);
                if (summary.Added > 0) SaveAutoCategories();
            }
        }

        private void ImportFoldersCore(ImportPlan plan, ScanSummary summary, GlobalProgressActionArgs p, int total, Dictionary<string, string> newPicks)
        {
            using (var steam = new SteamStore())
            {
                for (var i = 0; i < total; i++)
                {
                    if (p.CancelToken.IsCancellationRequested)
                    {
                        summary.Cancelled = true;
                        return;
                    }

                    var gameId = plan.NewFolders[i].Key;
                    var folder = plan.NewFolders[i].Value;
                    var label = GameNameCleaner.Clean(Path.GetFileName(folder));
                    var baseValue = i * StepsPerGame;

                    void Stage(int step, string what)
                    {
                        p.CurrentProgressValue = baseValue + step;
                        p.Text = $"Importing games: {i + 1} of {total}  ({(int)(100.0 * (baseValue + step) / (total * StepsPerGame))}%)" +
                                 $"{Environment.NewLine}{label}{Environment.NewLine}{what}";
                    }

                    Stage(0, "Detecting the game executable...");
                    GameScanResult result;
                    try
                    {
                        result = ExecutableScanner.ScanGameFolder(folder, null, Options);
                    }
                    catch (Exception e)
                    {
                        Logger.Error(e, $"Failed to scan {folder}");
                        p.CurrentProgressValue = baseValue + StepsPerGame;
                        continue;
                    }

                    if (result.Status != ScanStatus.Ok)
                    {
                        summary.Skipped.Add($"{result.FolderName} ({(result.Status == ScanStatus.InstallerOnly ? "installer only" : "no executable")})");
                        Logger.Info($"Skipped {folder}: {result.Status}");
                        p.CurrentProgressValue = baseValue + StepsPerGame;
                        continue;
                    }

                    Logger.Info($"{result.Name}: picked {result.Chosen.RelativePath} [{result.Confidence}] " +
                                $"{string.Join(", ", result.Chosen.Reasons)}; runner-up {result.RunnerUp?.ToString() ?? "none"}");
                    if (result.Confidence == Confidence.Low)
                    {
                        summary.LowConfidence.Add($"{result.Name} -> {result.Chosen.RelativePath}");
                    }

                    if (Settings.UnblockFiles)
                    {
                        Stage(0, "Unblocking files (removing Windows' downloaded-file warning)...");
                        var ub = Unblocker.UnblockFolder(folder);
                        if (ub.Unblocked > 0 || ub.Failed > 0) Logger.Info($"{result.Name}: unblocked {ub.Unblocked} of {ub.FilesChecked} files ({ub.Failed} failed)");
                    }

                    Stage(1, "Looking up artwork and details (Steam, then IGDB)...");
                    var meta = BuildMetadata(result, gameId, steam, out var autoCats);

                    Stage(2, "Downloading artwork and adding to library...");
                    try
                    {
                        PlayniteApi.Database.ImportGame(meta, this);
                        newPicks[gameId] = result.Chosen.RelativePath;
                        RememberAutoCategories(gameId, autoCats);
                        summary.Added++;
                        summary.AddedNames.Add($"{meta.Name}  ->  {result.Chosen.RelativePath}");
                    }
                    catch (Exception e)
                    {
                        Logger.Error(e, $"Failed to import {meta.Name}");
                    }

                    p.CurrentProgressValue = baseValue + StepsPerGame;
                }
            }

            p.Text = $"Importing games: {total} of {total}  (100%){Environment.NewLine}Done.";
        }

        // ------------------------------------------------------------------ descriptive categories

        /// <summary>Bump when the category rules change, so the library is re-categorised once (with progress).</summary>
        public const int CategoryRulesVersion = 1;

        private static readonly Guid IgdbPluginId = Guid.Parse("000001db-dbd1-46c6-b5d0-b1ba559d10e4");
        private readonly object autoCategoriesLock = new object();
        private Dictionary<string, List<string>> autoCategories;

        private string AutoCategoriesPath => Path.Combine(GetPluginUserDataPath(), "categories.json");

        /// <summary>gameId -> the categories this plugin assigned (so a refresh replaces only its own, never yours).</summary>
        private Dictionary<string, List<string>> AutoCategories
        {
            get
            {
                lock (autoCategoriesLock)
                {
                    if (autoCategories != null) return autoCategories;
                    try
                    {
                        autoCategories = File.Exists(AutoCategoriesPath)
                            ? Serialization.FromJsonFile<Dictionary<string, List<string>>>(AutoCategoriesPath)
                            : null;
                    }
                    catch (Exception e)
                    {
                        Logger.Warn(e, "Could not read categories.json");
                    }

                    autoCategories = autoCategories ?? new Dictionary<string, List<string>>();
                    return autoCategories;
                }
            }
        }

        private void RememberAutoCategories(string gameId, List<string> names)
        {
            if (names == null) return;
            var all = AutoCategories;
            lock (autoCategoriesLock) all[gameId] = names;
        }

        private void SaveAutoCategories()
        {
            var all = AutoCategories;
            lock (autoCategoriesLock)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(AutoCategoriesPath));
                    File.WriteAllText(AutoCategoriesPath, Serialization.ToJson(all, true));
                }
                catch (Exception e)
                {
                    Logger.Warn(e, "Could not write categories.json");
                }
            }
        }

        /// <summary>Gives the game exactly <paramref name="names"/> as its plugin categories; your own categories are kept.</summary>
        private bool SetAutoCategories(Game game, List<string> names, HashSet<string> removedNames)
        {
            List<string> old;
            var all = AutoCategories;
            lock (autoCategoriesLock) all.TryGetValue(game.GameId, out old);

            // Earlier versions put the game's genre names into categories without recording them.
            old = old ?? game.Genres?.Select(g => g.Name).ToList() ?? new List<string>();

            var fixedCats = new HashSet<string>(SmartFolderScannerSettings.SplitList(Settings.Categories), StringComparer.OrdinalIgnoreCase);
            var oldSet = new HashSet<string>(old, StringComparer.OrdinalIgnoreCase);
            var newSet = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            var ids = game.CategoryIds?.ToList() ?? new List<Guid>();
            var before = new HashSet<Guid>(ids);

            foreach (var id in ids.ToList())
            {
                var c = PlayniteApi.Database.Categories.Get(id);
                if (c != null && oldSet.Contains(c.Name) && !newSet.Contains(c.Name) && !fixedCats.Contains(c.Name))
                {
                    ids.Remove(id);
                    removedNames?.Add(c.Name);
                }
            }

            foreach (var n in names)
            {
                var c = PlayniteApi.Database.Categories.Add(n); // existing one when present
                if (!ids.Contains(c.Id)) ids.Add(c.Id);
            }

            lock (autoCategoriesLock) all[game.GameId] = names;
            if (before.SetEquals(ids)) return false;
            game.CategoryIds = ids.Count > 0 ? ids : null;
            return true;
        }

        private static int? SteamAppId(Game game)
        {
            var link = game.Links?.FirstOrDefault(l => l.Name == "Steam" && l.Url != null);
            var m = link == null ? null : Regex.Match(link.Url, @"/app/(\d+)");
            return m != null && m.Success ? int.Parse(m.Groups[1].Value) : (int?)null;
        }

        /// <summary>Re-categorises every game from this plugin behind the progress window. Must be called on the UI thread.</summary>
        public void RefreshCategoriesWithProgress()
        {
            if (!Settings.DescriptiveCategories) return;
            if (Interlocked.CompareExchange(ref importRunning, 1, 0) != 0) return;
            try
            {
                var games = PlayniteApi.Database.Games.Where(g => g.PluginId == Id && !string.IsNullOrEmpty(g.GameId)).OrderBy(g => g.Name).ToList();
                var updated = 0;
                if (games.Count > 0)
                {
                    PlayniteApi.Dialogs.ActivateGlobalProgress(
                        p => updated = RefreshCategories(games, p),
                        new GlobalProgressOptions("Smart Folder Scanner: updating categories...", true) { IsIndeterminate = false });
                }
                else
                {
                    Settings.CategoryRulesApplied = CategoryRulesVersion;
                    SavePluginSettings(Settings);
                }

                if (updated > 0)
                {
                    PlayniteApi.Notifications.Add(new NotificationMessage("SmartFolderScanner_categories",
                        $"Smart Folder Scanner updated the categories of {updated} game(s).", NotificationType.Info));
                }
            }
            finally
            {
                Interlocked.Exchange(ref importRunning, 0);
            }
        }

        private int RefreshCategories(List<Game> games, GlobalProgressActionArgs p)
        {
            p.IsIndeterminate = false;
            p.ProgressMaxValue = games.Count;
            p.CurrentProgressValue = 0;
            var removedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var updated = 0;
            var cancelled = false;

            using (var steam = new SteamStore())
            {
                for (var i = 0; i < games.Count; i++)
                {
                    if (p.CancelToken.IsCancellationRequested) { cancelled = true; break; }
                    var game = games[i];
                    var appId = SteamAppId(game);
                    p.Text = $"Updating categories: {i + 1} of {games.Count}  ({(int)(100.0 * i / games.Count)}%)" +
                             $"{Environment.NewLine}{game.Name}{Environment.NewLine}{(appId != null ? "Reading Steam tags..." : "Asking IGDB for genres and themes...")}";

                    try
                    {
                        List<string> ranked = null;
                        var changed = false;
                        if (appId != null)
                        {
                            var app = steam.GetApp(appId.Value);
                            if (app != null)
                            {
                                ranked = app.Tags;
                                if (Settings.ImportSteamMetadata && (game.TagIds == null || game.TagIds.Count == 0) && app.Tags.Count > 0)
                                {
                                    game.TagIds = app.Tags.Select(t => PlayniteApi.Database.Tags.Add(t).Id).Distinct().ToList();
                                    changed = true;
                                }
                            }
                        }
                        else
                        {
                            var igdb = QueryIgdb(game, false);
                            if (igdb != null)
                            {
                                ranked = igdb.Ranked;
                                if ((game.GenreIds == null || game.GenreIds.Count == 0) && igdb.Genres.Count > 0)
                                {
                                    game.GenreIds = igdb.Genres.Select(g => PlayniteApi.Database.Genres.Add(g).Id).Distinct().ToList();
                                    changed = true;
                                }

                                if ((game.TagIds == null || game.TagIds.Count == 0) && igdb.Themes.Count > 0)
                                {
                                    game.TagIds = igdb.Themes.Select(t => PlayniteApi.Database.Tags.Add(t).Id).Distinct().ToList();
                                    changed = true;
                                }
                            }
                        }

                        if (ranked != null)
                        {
                            var cats = CategoryBuilder.Build(ranked, Math.Max(1, Settings.MaxCategories));
                            changed |= SetAutoCategories(game, cats, removedNames);
                            Logger.Info($"Categories for {game.Name} ({(appId != null ? "Steam tags" : "IGDB")}): {string.Join(", ", cats)}");
                        }
                        else
                        {
                            Logger.Info($"No category source found for {game.Name}");
                        }

                        if (changed)
                        {
                            PlayniteApi.Database.Games.Update(game);
                            updated++;
                        }
                    }
                    catch (Exception e)
                    {
                        Logger.Warn(e, $"Could not update categories for {game.Name}");
                    }

                    p.CurrentProgressValue = i + 1;
                }
            }

            // drop categories this plugin created that no game uses any more ("Indie", "Early Access"...)
            foreach (var name in removedNames)
            {
                var cat = PlayniteApi.Database.Categories.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
                if (cat != null && !PlayniteApi.Database.Games.Any(g => g.CategoryIds != null && g.CategoryIds.Contains(cat.Id)))
                {
                    PlayniteApi.Database.Categories.Remove(cat.Id);
                }
            }

            SaveAutoCategories();
            if (!cancelled)
            {
                Settings.CategoryRulesApplied = CategoryRulesVersion;
                SavePluginSettings(Settings);
            }

            p.Text = $"Updating categories: {games.Count} of {games.Count}  (100%){Environment.NewLine}Done.";
            return updated;
        }

        // ------------------------------------------------------------------ IGDB (Playnite's built-in IGDB plugin)

        private sealed class IgdbData
        {
            public List<string> Genres = new List<string>();
            public List<string> Themes = new List<string>();
            public MetadataFile Cover;
            public MetadataFile Background;
            public string Description;
            public List<string> Developers = new List<string>();
            public List<string> Publishers = new List<string>();
            public ReleaseDate? ReleaseDate;
            public List<string> Ranked => Genres.Concat(Themes).ToList();
        }

        private static List<string> PropNames(IEnumerable<MetadataProperty> props) =>
            props?.OfType<MetadataNameProperty>().Select(n => n.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList() ?? new List<string>();

        /// <summary>
        /// Asks the IGDB plugin that ships with Playnite (no API key, automatic name match, no dialogs).
        /// Returns null when the plugin is missing/disabled or IGDB has no match.
        /// </summary>
        private IgdbData QueryIgdb(Game game, bool full)
        {
            var igdb = PlayniteApi.Addons.Plugins.OfType<MetadataPlugin>().FirstOrDefault(pl => pl.Id == IgdbPluginId);
            if (igdb == null) return null;
            try
            {
                using (var provider = igdb.GetMetadataProvider(new MetadataRequestOptions(game, true)))
                {
                    var fields = provider?.AvailableFields;
                    if (fields == null || fields.Count == 0) return null;
                    var args = new GetMetadataFieldArgs();
                    var d = new IgdbData();
                    if (fields.Contains(MetadataField.Genres)) d.Genres = PropNames(provider.GetGenres(args));
                    if (fields.Contains(MetadataField.Tags)) d.Themes = PropNames(provider.GetTags(args));
                    if (full)
                    {
                        if (fields.Contains(MetadataField.CoverImage)) d.Cover = provider.GetCoverImage(args);
                        if (fields.Contains(MetadataField.BackgroundImage)) d.Background = provider.GetBackgroundImage(args);
                        if (fields.Contains(MetadataField.Description)) d.Description = provider.GetDescription(args);
                        if (fields.Contains(MetadataField.Developers)) d.Developers = PropNames(provider.GetDevelopers(args));
                        if (fields.Contains(MetadataField.Publishers)) d.Publishers = PropNames(provider.GetPublishers(args));
                        if (fields.Contains(MetadataField.ReleaseDate)) d.ReleaseDate = provider.GetReleaseDate(args);
                    }

                    return d;
                }
            }
            catch (Exception e)
            {
                Logger.Warn(e, $"IGDB lookup failed for {game.Name}");
                return null;
            }
        }

        // ------------------------------------------------------------------ Steam retries

        /// <summary>Bump when Steam matching or genre lookup improves, so earlier misses are retried once.</summary>
        private const int SteamMatcherVersion = 3;

        private string SteamStatePath => Path.Combine(GetPluginUserDataPath(), "steam.json");

        /// <summary>
        /// Games that got no Steam match, or matched but got no genres, are looked up again once per matcher version.
        /// Found data fills in what is missing: Steam artwork, empty details, genres (and genre categories).
        /// </summary>
        private void RetrySteamWhereMissing()
        {
            if (!(Settings.DownloadSteamArtwork || Settings.ImportSteamMetadata || Settings.DescriptiveCategories)) return;

            Dictionary<string, int> state;
            try { state = File.Exists(SteamStatePath) ? Serialization.FromJsonFile<Dictionary<string, int>>(SteamStatePath) : null; }
            catch (Exception) { state = null; }
            state = state ?? new Dictionary<string, int>();

            var fixedGames = new List<string>();
            var candidates = PlayniteApi.Database.Games.Where(g => g.PluginId == Id && !string.IsNullOrEmpty(g.GameId)).ToList();
            using (var steam = new SteamStore())
            {
                foreach (var game in candidates)
                {
                    var steamLink = game.Links?.FirstOrDefault(l => l.Name == "Steam" && l.Url != null);
                    var hasGenres = game.GenreIds != null && game.GenreIds.Count > 0;
                    if (steamLink != null && hasGenres) continue;
                    if (state.TryGetValue(game.GameId, out var checkedVersion) && checkedVersion >= SteamMatcherVersion) continue;
                    state[game.GameId] = SteamMatcherVersion;

                    SteamAppInfo app = null;
                    try
                    {
                        var idMatch = steamLink == null ? null : Regex.Match(steamLink.Url, @"/app/(\d+)");
                        if (idMatch != null && idMatch.Success)
                        {
                            app = steam.GetApp(int.Parse(idMatch.Groups[1].Value));
                        }
                        else
                        {
                            // match on the folder name, not the (possibly user-edited) display name
                            var folderName = string.IsNullOrEmpty(game.InstallDirectory) ? game.Name : GameNameCleaner.Clean(Path.GetFileName(game.InstallDirectory.TrimEnd('\\')));
                            app = steam.Find(folderName, out _);
                        }
                    }
                    catch (Exception e)
                    {
                        Logger.Warn(e, $"Steam retry failed for {game.Name}");
                    }

                    if (app == null) continue;
                    if (ApplyLateSteamData(game, app, steam, steamLink == null))
                    {
                        fixedGames.Add(game.Name);
                        Logger.Info($"Steam data added later for {game.Name}: app {app.AppId} \"{app.Name}\"");
                    }
                }
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SteamStatePath));
                File.WriteAllText(SteamStatePath, Serialization.ToJson(state, true));
            }
            catch (Exception e)
            {
                Logger.Warn(e, "Could not write steam.json");
            }

            if (fixedGames.Count > 0)
            {
                PlayniteApi.Notifications.Add(new NotificationMessage("SmartFolderScanner_steamretry",
                    "Smart Folder Scanner found Steam data for: " + string.Join(", ", fixedGames), NotificationType.Info));
            }
        }

        private bool ApplyLateSteamData(Game game, SteamAppInfo app, SteamStore steam, bool newMatch)
        {
            var changed = false;

            if (newMatch && Settings.DownloadSteamArtwork)
            {
                // Steam artwork replaces whatever a generic metadata source filled in for the unmatched game
                var cover = DownloadIntoDb(steam, app.CoverUrl, game);
                if (cover != null) { RemoveDbFile(game.CoverImage); game.CoverImage = cover; changed = true; }
                var bg = DownloadIntoDb(steam, app.BackgroundUrl, game);
                if (bg != null) { RemoveDbFile(game.BackgroundImage); game.BackgroundImage = bg; changed = true; }
            }

            if (Settings.ImportSteamMetadata)
            {
                if (newMatch)
                {
                    if (string.IsNullOrWhiteSpace(game.Description) && !string.IsNullOrWhiteSpace(app.ShortDescription))
                    {
                        game.Description = System.Net.WebUtility.HtmlDecode(app.ShortDescription);
                        changed = true;
                    }

                    if ((game.DeveloperIds == null || game.DeveloperIds.Count == 0) && app.Developers.Count > 0)
                    {
                        game.DeveloperIds = app.Developers.Select(d => PlayniteApi.Database.Companies.Add(System.Net.WebUtility.HtmlDecode(d).Trim()).Id).Distinct().ToList();
                        changed = true;
                    }

                    if ((game.PublisherIds == null || game.PublisherIds.Count == 0) && app.Publishers.Count > 0)
                    {
                        game.PublisherIds = app.Publishers.Select(d => PlayniteApi.Database.Companies.Add(System.Net.WebUtility.HtmlDecode(d).Trim()).Id).Distinct().ToList();
                        changed = true;
                    }

                    if (game.ReleaseDate == null && app.ReleaseDate.HasValue)
                    {
                        game.ReleaseDate = new ReleaseDate(app.ReleaseDate.Value);
                        changed = true;
                    }

                    var links = game.Links?.ToList() ?? new List<Link>();
                    links.Add(new Link("Steam", app.StoreUrl));
                    game.Links = new System.Collections.ObjectModel.ObservableCollection<Link>(links);
                    changed = true;
                }

                if ((game.GenreIds == null || game.GenreIds.Count == 0) && app.Genres.Count > 0)
                {
                    game.GenreIds = app.Genres.Select(g => PlayniteApi.Database.Genres.Add(g).Id).Distinct().ToList();
                    changed = true;
                }
            }

            if (Settings.ImportSteamMetadata && (game.TagIds == null || game.TagIds.Count == 0) && app.Tags.Count > 0)
            {
                game.TagIds = app.Tags.Select(t => PlayniteApi.Database.Tags.Add(t).Id).Distinct().ToList();
                changed = true;
            }

            if (Settings.DescriptiveCategories && app.Tags.Count > 0)
            {
                changed |= SetAutoCategories(game, CategoryBuilder.Build(app.Tags, Math.Max(1, Settings.MaxCategories)), null);
                SaveAutoCategories();
            }

            if (changed)
            {
                PlayniteApi.Database.Games.Update(game);
            }

            return changed;
        }

        /// <summary>
        /// Background pass on startup: games that were re-downloaded or patched can be blocked again, so every
        /// installed game folder from this plugin is unblocked (cheap when there is nothing to do).
        /// </summary>
        private void UnblockLibrary()
        {
            if (!Settings.UnblockFiles) return;
            var unblockedGames = new List<string>();
            var total = 0;
            foreach (var game in PlayniteApi.Database.Games.Where(g => g.PluginId == Id && g.IsInstalled && !string.IsNullOrEmpty(g.InstallDirectory)).ToList())
            {
                var r = Unblocker.UnblockFolder(game.InstallDirectory);
                if (r.Unblocked > 0)
                {
                    total += r.Unblocked;
                    unblockedGames.Add($"{game.Name} ({r.Unblocked})");
                    Logger.Info($"Unblocked {r.Unblocked} of {r.FilesChecked} files in {game.Name} ({r.Failed} failed)");
                }
                else if (r.Failed > 0)
                {
                    Logger.Warn($"Could not unblock {r.Failed} file(s) in {game.Name}");
                }
            }

            if (unblockedGames.Count > 0)
            {
                PlayniteApi.Notifications.Add(new NotificationMessage("SmartFolderScanner_unblocked",
                    $"Smart Folder Scanner unblocked {total} downloaded file(s) so Windows won't ask before running: {string.Join(", ", unblockedGames)}",
                    NotificationType.Info));
            }
        }

        // ------------------------------------------------------------------ remembered picks

        private const string InstallDirPrefix = "{InstallDir}\\";
        private readonly object picksLock = new object();

        private string PicksPath => Path.Combine(GetPluginUserDataPath(), "picks.json");

        /// <summary>gameId -> executable (relative to the game folder) that this plugin chose.</summary>
        private Dictionary<string, string> LoadPicks()
        {
            try
            {
                if (File.Exists(PicksPath))
                {
                    return Serialization.FromJsonFile<Dictionary<string, string>>(PicksPath) ?? new Dictionary<string, string>();
                }
            }
            catch (Exception e)
            {
                Logger.Warn(e, "Could not read picks.json");
            }

            return new Dictionary<string, string>();
        }

        private void RecordPicks(Dictionary<string, string> picks)
        {
            if (picks.Count == 0) return;
            lock (picksLock)
            {
                var all = LoadPicks();
                foreach (var kv in picks) all[kv.Key] = kv.Value;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(PicksPath));
                    File.WriteAllText(PicksPath, Serialization.ToJson(all, true));
                }
                catch (Exception e)
                {
                    Logger.Warn(e, "Could not write picks.json");
                }
            }
        }

        /// <summary>
        /// Re-runs the scanner for games this plugin imported. When the scanner now prefers a different exe and the
        /// play action is still exactly the one the plugin set (the user has not changed it), the action is updated.
        /// </summary>
        private void CorrectEarlierPicks()
        {
            var picks = LoadPicks();
            var updates = new Dictionary<string, string>();
            var corrected = new List<string>();

            foreach (var game in PlayniteApi.Database.Games.Where(g => g.PluginId == Id && !string.IsNullOrEmpty(g.GameId)).ToList())
            {
                if (string.IsNullOrEmpty(game.InstallDirectory) || !Directory.Exists(game.InstallDirectory)) continue;
                var play = game.GameActions?.Where(a => a.IsPlayAction).ToList();
                if (play == null || play.Count != 1) continue;
                var action = play[0];
                if (action.Type != GameActionType.File || action.Path == null ||
                    !action.Path.StartsWith(InstallDirPrefix, StringComparison.OrdinalIgnoreCase)) continue;

                var currentRel = action.Path.Substring(InstallDirPrefix.Length);
                if (!picks.TryGetValue(game.GameId, out var recorded))
                {
                    // imported before picks were remembered: the {InstallDir} action is the plugin's own
                    recorded = currentRel;
                    updates[game.GameId] = currentRel;
                }

                if (!currentRel.Equals(recorded, StringComparison.OrdinalIgnoreCase)) continue; // the user chose another exe

                GameScanResult r;
                try { r = ExecutableScanner.ScanGameFolder(game.InstallDirectory, null, Options); }
                catch (Exception e) { Logger.Warn(e, $"Re-check failed for {game.Name}"); continue; }
                if (r.Status != ScanStatus.Ok || r.Chosen.RelativePath.Equals(recorded, StringComparison.OrdinalIgnoreCase)) continue;

                var actions = game.GameActions.Where(a => !a.IsPlayAction).ToList();
                actions.Insert(0, PlayAction(r));
                game.GameActions = new System.Collections.ObjectModel.ObservableCollection<GameAction>(actions);
                PlayniteApi.Database.Games.Update(game);
                updates[game.GameId] = r.Chosen.RelativePath;
                corrected.Add($"{game.Name}: {recorded} -> {r.Chosen.RelativePath}");
                Logger.Info($"Corrected exe for {game.Name}: {recorded} -> {r.Chosen.RelativePath} [{r.Confidence}]");
            }

            RecordPicks(updates);
            if (corrected.Count > 0)
            {
                PlayniteApi.Notifications.Add(new NotificationMessage("SmartFolderScanner_corrected",
                    "Smart Folder Scanner corrected the executable for: " + string.Join("; ", corrected), NotificationType.Info));
            }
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

        private GameMetadata BuildMetadata(GameScanResult result, string gameId, SteamStore steam, out List<string> autoCats)
        {
            autoCats = null;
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
            if (Settings.DownloadSteamArtwork || Settings.ImportSteamMetadata || Settings.DescriptiveCategories || Settings.UseSteamName)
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

            var max = Math.Max(1, Settings.MaxCategories);
            if (app != null)
            {
                ApplySteam(meta, app);
                if (Settings.DescriptiveCategories) autoCats = CategoryBuilder.Build(app.Tags, max);
            }
            else if (Settings.DownloadSteamArtwork || Settings.ImportSteamMetadata || Settings.DescriptiveCategories)
            {
                // not on Steam: Playnite's IGDB plugin
                var igdb = QueryIgdb(new Game(result.Name) { InstallDirectory = result.FolderPath }, true);
                Logger.Info(igdb == null ? $"{result.Name}: no IGDB match either" : $"{result.Name}: using IGDB");
                if (igdb != null)
                {
                    if (Settings.DownloadSteamArtwork)
                    {
                        meta.CoverImage = igdb.Cover;
                        meta.BackgroundImage = igdb.Background;
                    }

                    if (Settings.ImportSteamMetadata)
                    {
                        if (!string.IsNullOrWhiteSpace(igdb.Description)) meta.Description = igdb.Description;
                        if (igdb.Genres.Count > 0) meta.Genres = Names(igdb.Genres);
                        if (igdb.Themes.Count > 0) meta.Tags = Names(igdb.Themes);
                        if (igdb.Developers.Count > 0) meta.Developers = Names(igdb.Developers);
                        if (igdb.Publishers.Count > 0) meta.Publishers = Names(igdb.Publishers);
                        if (igdb.ReleaseDate.HasValue) meta.ReleaseDate = igdb.ReleaseDate;
                    }

                    if (Settings.DescriptiveCategories) autoCats = CategoryBuilder.Build(igdb.Ranked, max);
                }
            }

            if (autoCats != null)
            {
                foreach (var c in autoCats) meta.Categories.Add(new MetadataNameProperty(c));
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
                if (app.Tags.Count > 0) meta.Tags = Names(app.Tags);
                if (app.ReleaseDate.HasValue) meta.ReleaseDate = new ReleaseDate(app.ReleaseDate.Value);
                meta.Links = new List<Link> { new Link("Steam", app.StoreUrl) };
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
                Description = "Import new games now",
                Action = _ => ImportNow()
            };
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
            var redetected = new Dictionary<string, string>();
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
                    if (g.PluginId == Id && !string.IsNullOrEmpty(g.GameId)) redetected[g.GameId] = r.Chosen.RelativePath;
                    changed.Add($"{g.Name} -> {r.Chosen.RelativePath} [{r.Confidence}]");
                }
            }, new GlobalProgressOptions("Smart Folder Scanner: re-detecting executables...", false));
            RecordPicks(redetected);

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
