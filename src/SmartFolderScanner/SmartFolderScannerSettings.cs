using System;
using System.Collections.Generic;
using System.Linq;
using Playnite.SDK;
using Playnite.SDK.Data;

namespace SmartFolderScanner
{
    public class SmartFolderScannerSettings : ObservableObject
    {
        private List<string> scanFolders = new List<string>();
        private string categories = "";
        private string ignoredFolders = "";
        private bool downloadSteamArtwork = true;
        private bool importSteamMetadata = true;
        private bool useSteamName;
        private bool descriptiveCategories = true;
        private int maxCategories = 6;
        private bool iconFromExe = true;
        private bool markMissingUninstalled = true;
        private bool autoImportOnStartup = true;
        private bool unblockFiles = true;
        private int maxScanDepth = 6;

        /// <summary>Library roots. Every immediate sub-folder of a root is one game.</summary>
        public List<string> ScanFolders { get => scanFolders; set => SetValue(ref scanFolders, value); }

        /// <summary>Comma-separated categories given to every imported game.</summary>
        public string Categories { get => categories; set => SetValue(ref categories, value); }

        /// <summary>Comma-separated folder names to skip.</summary>
        public string IgnoredFolders { get => ignoredFolders; set => SetValue(ref ignoredFolders, value); }

        public bool DownloadSteamArtwork { get => downloadSteamArtwork; set => SetValue(ref downloadSteamArtwork, value); }
        public bool ImportSteamMetadata { get => importSteamMetadata; set => SetValue(ref importSteamMetadata, value); }

        /// <summary>Off by default: the folder name is the game name.</summary>
        public bool UseSteamName { get => useSteamName; set => SetValue(ref useSteamName, value); }

        /// <summary>
        /// Descriptive categories: top Steam user tags ("Base Building", "World War II"), or IGDB genres and themes for
        /// games that are not on Steam.
        /// </summary>
        public bool DescriptiveCategories { get => descriptiveCategories; set => SetValue(ref descriptiveCategories, value); }

        public int MaxCategories { get => maxCategories; set => SetValue(ref maxCategories, value); }

        /// <summary>Category rules version already applied to the library (see SmartFolderScannerPlugin.CategoryRulesVersion).</summary>
        public int CategoryRulesApplied { get; set; }
        public bool IconFromExe { get => iconFromExe; set => SetValue(ref iconFromExe, value); }
        public bool MarkMissingUninstalled { get => markMissingUninstalled; set => SetValue(ref markMissingUninstalled, value); }
        /// <summary>Import new game folders every time Playnite starts.</summary>
        public bool AutoImportOnStartup { get => autoImportOnStartup; set => SetValue(ref autoImportOnStartup, value); }

        /// <summary>Remove the downloaded-file "Mark of the Web" so Windows does not ask "Do you want to run this file?".</summary>
        public bool UnblockFiles { get => unblockFiles; set => SetValue(ref unblockFiles, value); }

        public int MaxScanDepth { get => maxScanDepth; set => SetValue(ref maxScanDepth, value); }

        [DontSerialize]
        public string ScanFoldersText
        {
            get => string.Join(Environment.NewLine, ScanFolders ?? new List<string>());
            set
            {
                ScanFolders = (value ?? "")
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim().Trim('"'))
                    .Where(s => s.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                OnPropertyChanged();
            }
        }

        public static List<string> SplitList(string text)
        {
            return (text ?? "").Split(',', ';').Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public class SmartFolderScannerSettingsViewModel : ObservableObject, ISettings
    {
        private readonly SmartFolderScannerPlugin plugin;
        private SmartFolderScannerSettings editingClone;
        private SmartFolderScannerSettings settings;

        public SmartFolderScannerSettings Settings { get => settings; set => SetValue(ref settings, value); }

        public RelayCommand AddFolderCommand { get; }

        public SmartFolderScannerSettingsViewModel(SmartFolderScannerPlugin plugin)
        {
            this.plugin = plugin;
            Settings = plugin.LoadPluginSettings<SmartFolderScannerSettings>() ?? new SmartFolderScannerSettings();
            AddFolderCommand = new RelayCommand(() =>
            {
                var path = plugin.PlayniteApi.Dialogs.SelectFolder();
                if (!string.IsNullOrEmpty(path))
                {
                    Settings.ScanFolders = Settings.ScanFolders.Concat(new[] { path }).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    Settings.OnPropertyChanged(nameof(SmartFolderScannerSettings.ScanFoldersText));
                }
            });
        }

        public void BeginEdit() => editingClone = Serialization.GetClone(Settings);

        public void CancelEdit() => Settings = editingClone;

        public void EndEdit()
        {
            // turning descriptive categories on, or changing how many, re-applies them to the games already in the library
            var changed = Settings.DescriptiveCategories &&
                          (editingClone == null || !editingClone.DescriptiveCategories || editingClone.MaxCategories != Settings.MaxCategories);
            if (changed) Settings.CategoryRulesApplied = 0;
            plugin.SavePluginSettings(Settings);
            if (changed) plugin.PlayniteApi.MainView.UIDispatcher.BeginInvoke(new Action(plugin.RefreshCategoriesWithProgress));
        }

        public bool VerifySettings(out List<string> errors)
        {
            errors = new List<string>();
            foreach (var f in Settings.ScanFolders)
            {
                if (!System.IO.Directory.Exists(f)) errors.Add($"Scan folder does not exist: {f}");
            }

            if (Settings.MaxScanDepth < 1 || Settings.MaxScanDepth > 12) errors.Add("Max scan depth must be between 1 and 12.");
            if (Settings.MaxCategories < 1 || Settings.MaxCategories > 20) errors.Add("Categories per game must be between 1 and 20.");
            return errors.Count == 0;
        }
    }
}
