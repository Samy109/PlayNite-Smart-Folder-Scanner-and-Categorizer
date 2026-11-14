using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Playnite.SDK;
using SmartFolderScanner.Core;

namespace SmartFolderScanner
{
    /// <summary>Read-only table of what an import would do: folder, name, chosen exe, confidence, runner-up, reasons.</summary>
    public static class PreviewWindow
    {
        public sealed class Row
        {
            public string Folder { get; set; }
            public string Name { get; set; }
            public string Status { get; set; }
            public string Executable { get; set; }
            public string Confidence { get; set; }
            public string Score { get; set; }
            public string RunnerUp { get; set; }
            public string Why { get; set; }
        }

        public static void Show(IPlayniteAPI api, List<GameScanResult> results)
        {
            var rows = results
                .OrderBy(r => r.Status == ScanStatus.Ok ? (int)r.Confidence : -1)
                .ThenBy(r => r.Name)
                .Select(r => new Row
                {
                    Folder = r.FolderName,
                    Name = r.Name,
                    Status = r.Status == ScanStatus.Ok ? "Import" : r.Status == ScanStatus.InstallerOnly ? "Skip: installer only" : "Skip: no executable",
                    Executable = r.Chosen?.RelativePath ?? "",
                    Confidence = r.Status == ScanStatus.Ok ? r.Confidence.ToString() : "",
                    Score = r.Chosen != null ? r.Chosen.Score.ToString("0") : "",
                    RunnerUp = r.RunnerUp != null ? $"{r.RunnerUp.RelativePath} ({r.RunnerUp.Score:0})" : "",
                    Why = r.Chosen != null ? string.Join(", ", r.Chosen.Reasons) : string.Join(", ", r.RejectedCandidates.Select(c => $"{c.RelativePath}: {c.RejectReason}"))
                })
                .ToList();

            var grid = new DataGrid
            {
                ItemsSource = rows,
                AutoGenerateColumns = true,
                IsReadOnly = true,
                CanUserSortColumns = true,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                Margin = new Thickness(10)
            };

            var window = api.Dialogs.CreateWindow(new WindowCreationOptions { ShowCloseButton = true, ShowMaximizeButton = true, ShowMinimizeButton = false });
            window.Title = $"Smart Folder Scanner - preview ({rows.Count(r => r.Status == "Import")} to import, {rows.Count(r => r.Status != "Import")} skipped)";
            window.Width = 1300;
            window.Height = 750;
            window.Content = grid;
            window.Owner = api.Dialogs.GetCurrentAppWindow();
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            window.ShowDialog();
        }
    }
}
