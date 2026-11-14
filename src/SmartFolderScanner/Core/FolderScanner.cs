using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SmartFolderScanner.Core
{
    /// <summary>Treats every immediate sub-folder of a library root as one game.</summary>
    public static class FolderScanner
    {
        public static IEnumerable<string> GameFolders(string root, IEnumerable<string> ignoredNames = null)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                yield break;
            }

            var ignored = new HashSet<string>(
                (ignoredNames ?? Enumerable.Empty<string>()).Select(s => s.Trim()).Where(s => s.Length > 0),
                StringComparer.OrdinalIgnoreCase);

            string[] dirs;
            try
            {
                dirs = Directory.GetDirectories(root);
            }
            catch (Exception)
            {
                yield break;
            }

            foreach (var d in dirs.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(d);
                if (ignored.Contains(name) || name.StartsWith("$") || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                FileAttributes attr;
                try { attr = File.GetAttributes(d); } catch (Exception) { continue; }
                if ((attr & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;

                yield return d;
            }
        }

        public static IEnumerable<GameScanResult> ScanRoot(string root, IEnumerable<string> ignoredNames = null, ScanOptions options = null)
        {
            foreach (var folder in GameFolders(root, ignoredNames))
            {
                yield return ExecutableScanner.ScanGameFolder(folder, null, options);
            }
        }
    }
}
