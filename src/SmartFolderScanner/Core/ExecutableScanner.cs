using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace SmartFolderScanner.Core
{
    public enum ScanStatus
    {
        Ok,
        NoExecutable,
        InstallerOnly
    }

    public enum Confidence
    {
        None,
        Low,
        Medium,
        High
    }

    public sealed class ExeCandidate
    {
        public string FullPath { get; set; }
        public string RelativePath { get; set; }
        public int Depth { get; set; }
        public long Size { get; set; }
        public double Score { get; set; }
        public bool Rejected { get; set; }
        public string RejectReason { get; set; }
        public List<string> Reasons { get; } = new List<string>();

        internal bool IsUnrealStub { get; set; }
        internal bool IsUnrealShipping { get; set; }

        internal void Add(double points, string reason)
        {
            if (Math.Abs(points) < 0.05) return;
            Score += points;
            Reasons.Add((points > 0 ? "+" : "") + points.ToString("0") + " " + reason);
        }

        public override string ToString() => $"{RelativePath} ({Score:0})";
    }

    public sealed class GameScanResult
    {
        public string FolderPath { get; set; }
        public string FolderName { get; set; }
        public string Name { get; set; }
        public ScanStatus Status { get; set; }
        public Confidence Confidence { get; set; }
        public ExeCandidate Chosen { get; set; }

        /// <summary>Surviving candidates, best first.</summary>
        public List<ExeCandidate> Candidates { get; set; } = new List<ExeCandidate>();

        public List<ExeCandidate> RejectedCandidates { get; set; } = new List<ExeCandidate>();

        public ExeCandidate RunnerUp => Candidates.Count > 1 ? Candidates[1] : null;

        public override string ToString() => $"{Name}: {Status} {Chosen?.RelativePath} [{Confidence}]";
    }

    public sealed class ScanOptions
    {
        public int MaxDepth { get; set; } = 6;
        public int MaxExecutables { get; set; } = 2000;
    }

    /// <summary>
    /// Picks the single executable that actually starts the game inside a game folder.
    /// Every exe is scored on: how well its name / version-info matches the game name, engine structure
    /// (Unity "X_Data", Unreal root stubs vs "-Shipping" binaries), PE type (GUI vs console, 64 vs 32 bit),
    /// depth, size and a long list of things that are known not to be games (redists, crash handlers,
    /// uninstallers, launchers, editors, servers, config tools...).
    /// </summary>
    public static class ExecutableScanner
    {
        private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        // ---- hard rejects ------------------------------------------------------------------------------

        private static readonly Regex InstallerName = new Regex(
            @"^(unins\d*|uninst.*|uninstall.*|setup.*|.*[-_ ]setup|install(er)?|.*installer.*|install[-_ ].*|autorun|gdfinstall)$", Opt);

        private static readonly Regex RejectName = new Regex(
            @"^(" +
            @"vc_?redist.*|vcredist.*|dxsetup|dxwebsetup|directx.*|oalinst|dotnetfx.*|ndp\d+.*|windowsdesktop-runtime.*|dotnet-runtime.*|" +
            @"ue\dredist.*|ue4prereqsetup.*|.*prereq.*|physx.*setup.*|xnafx.*|" +
            @"crashreportclient|unitycrashhandler(32|64)?|crashpad_handler|crashsender.*|crashhandler.*|crashreporter.*|bssndrpt.*|bugsplat.*|" +
            @"createdump|unrealcefsubprocess|epicwebhelper|cefsharp\..*|.*browsersubprocess|qtwebengineprocess|cefprocess|" +
            @"(ue3)?shadercompileworker|unrealpak|unrealversionselector|quicksfv|7z|7za|7zg|unrar|rar|winrar|elevate|notification_helper|" +
            @"easyanticheat(_eos)?_setup|eac_setup|beservice.*|battleye.*installer|steamerrorreporter|steamservice|steam_dll|" +
            @"python[w0-9.]*|java[w]?|jabswitch|jjs|keytool|kinit|klist|ktab|orbd|pack200|rmid|rmiregistry|servertool|tnameserv|unpack200|" +
            @"node|cmd|powershell|conhost|vrmonitor|lame|ffmpeg|ffprobe|dxdiag|regsvr32|msiexec|" +
            @"(tools|launcher|crs)-?(handler|uploader)|cleanup|touchup|vp6install" +
            @")$", Opt);

        private static readonly HashSet<string> RejectDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "_commonredist", "commonredist", "_redist", "redist", "redistributable", "redistributables", "directx", "vcredist",
            "dotnet", "dotnetfx", "__installer", "_installer", "installer", "installers", "$pluginsdir", "__macosx", "prerequisites",
            "prereqs", "prereq", "_support", "support", "melonloader", "bepinex", "userlibs", "unity_cloud_interop", "monobleedingedge",
            "jre", "jdk", "java", "python", "easyanticheat", "battleye", "crashreporter", "crashpad", "cef", "swiftshader",
            "$recycle.bin", "system volume information", "_steamworks", "steamworks shared", "uninstall", "uninstaller"
        };

        // ---- soft penalties -------------------------------------------------------------------------------

        private static readonly Penalty[] NamePenalties =
        {
            new Penalty("launcher|launch[-_ ]?pad", -35, "launcher"),
            new Penalty("config|settings|setup|options|cfg|configurator", -45, "settings/config tool"),
            new Penalty("editor|modtool|moddingtool|modkit|devkit|toolkit|sdk|tools?$|^tools?", -40, "editor/tool"),
            new Penalty("server|dedicated|(^|[-_ ])ds$|srcds|_srv", -40, "server"),
            new Penalty("benchmark", -30, "benchmark"),
            new Penalty("crash|report|dump|debug", -60, "crash/debug tool"),
            new Penalty("updat|patcher|^patch|[-_ ]patch$", -50, "updater/patcher"),
            new Penalty("helper|service|browser|agent|overlay|subprocess|webview|renderer", -45, "helper process"),
            new Penalty("install|cleanup|touchup|register|activat|redist|prereq|repair|verify|integrity", -60, "installer/maintenance"),
            new Penalty("loader|inject|bootstrap|wrapper|proxy", -20, "loader/bootstrapper"),
            new Penalty("(^|[-_ ])(dx9|dx10|dx11|d3d9|d3d11|legacy|safe|safemode|compat|vulkan|opengl|vr)([-_ ]|$)|_fpb$", -8, "alternate render/variant build"),
            new Penalty("^(test|demo|sample|example)s?$", -20, "test/sample"),
        };

        private sealed class Penalty
        {
            public Penalty(string pattern, double points, string reason)
            {
                Pattern = new Regex(pattern, Opt);
                Points = points;
                Reason = reason;
            }

            public Regex Pattern { get; }
            public double Points { get; }
            public string Reason { get; }
        }

        private static readonly Regex ToolWords = new Regex(
            @"\b(editor|launcher|server|dedicated|config\w*|settings|setup|tools?|sdk|benchmark|updater|patcher|crash|uninstall\w*|installer|map maker|level editor|mod ?kit)\b", Opt);

        private static readonly Regex NoiseForName = new Regex(
            @"[-_ .]?(win(32|64)|x(64|86)|dx(9|1[0-2])|d3d(9|1[0-2])|vulkan|opengl|-?shipping|64bit|32bit|_fpb)(?![a-z])", Opt);

        private static readonly HashSet<string> GenericGameNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "game", "play", "start", "main", "run", "launch", "app", "client"
        };

        private static readonly HashSet<string> PenalisedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "tools", "tool", "editor", "editors", "sdk", "server", "servers", "dedicated", "launcher", "resources", "plugins",
            "mods", "extras", "bonus", "docs", "documentation", "manual", "utils", "utilities", "engine", "thirdparty",
            "third_party", "3rdparty", "redistrib", "benchmark", "modding", "devtools", "sandbox", "test", "tests"
        };

        private static readonly HashSet<string> Bit32Dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "win32", "x86", "32bit", "bin32", "binaries32", "32"
        };

        private static readonly string[] Bit64Dirs = { "win64", "x64", "64bit", "bin64", "binaries64", "64" };

        // ---------------------------------------------------------------------------------------------------

        public static GameScanResult ScanGameFolder(string folderPath, string gameName = null, ScanOptions options = null)
        {
            options = options ?? new ScanOptions();
            var folderName = Path.GetFileName(folderPath.TrimEnd('\\', '/'));
            var result = new GameScanResult
            {
                FolderPath = folderPath,
                FolderName = folderName,
                Name = gameName ?? GameNameCleaner.Clean(folderName)
            };

            var all = EnumerateExecutables(folderPath, options).ToList();
            var survivors = new List<ExeCandidate>();
            var installerSeen = false;

            foreach (var c in all)
            {
                var stem = Path.GetFileNameWithoutExtension(c.FullPath);
                if (InstallerName.IsMatch(stem))
                {
                    c.Rejected = true;
                    c.RejectReason = "installer/uninstaller";
                    installerSeen |= !stem.StartsWith("unins", StringComparison.OrdinalIgnoreCase);
                }
                else if (RejectName.IsMatch(stem))
                {
                    c.Rejected = true;
                    c.RejectReason = "known non-game executable";
                }

                if (c.Rejected)
                {
                    result.RejectedCandidates.Add(c);
                }
                else
                {
                    survivors.Add(c);
                }
            }

            foreach (var c in survivors)
            {
                Score(c, result.Name, folderPath);
            }

            // Version-info can reveal installers/crash tools the file name did not
            foreach (var c in survivors.Where(c => c.Rejected).ToList())
            {
                survivors.Remove(c);
                result.RejectedCandidates.Add(c);
                if (c.RejectReason.Contains("installer")) installerSeen = true;
            }

            // "wic_online" / "TS4_x64_fpb" / "Game-DX12": a suffixed variant of another exe in the same folder
            foreach (var c in survivors)
            {
                var stem = Path.GetFileNameWithoutExtension(c.FullPath);
                var dir = Path.GetDirectoryName(c.FullPath);
                var baseExe = survivors.FirstOrDefault(o => o != c &&
                    string.Equals(Path.GetDirectoryName(o.FullPath), dir, StringComparison.OrdinalIgnoreCase) &&
                    IsSuffixVariant(stem, Path.GetFileNameWithoutExtension(o.FullPath)));
                if (baseExe != null)
                {
                    c.Add(-12, $"variant of {Path.GetFileName(baseExe.FullPath)}");
                }
            }

            // Unreal: prefer the root launcher stub over the deep -Shipping binary when both are present
            var hasStub = survivors.Any(c => c.IsUnrealStub);
            foreach (var c in survivors.Where(c => c.IsUnrealShipping))
            {
                if (hasStub)
                    c.Add(-40, "Unreal -Shipping binary (root launcher present)");
                else
                    c.Add(+25, "Unreal -Shipping binary (no root launcher)");
            }

            result.Candidates = survivors.OrderByDescending(c => c.Score).ThenBy(c => c.Depth).ThenBy(c => c.RelativePath.Length).ToList();

            if (result.Candidates.Count == 0)
            {
                result.Status = installerSeen ? ScanStatus.InstallerOnly : ScanStatus.NoExecutable;
                result.Confidence = Confidence.None;
                return result;
            }

            result.Status = ScanStatus.Ok;
            result.Chosen = result.Candidates[0];
            if (result.Candidates.Count == 1)
            {
                result.Confidence = Confidence.High;
            }
            else
            {
                // A DX9 / 32-bit / "_fpb" build of the same exe is not a competing choice; measure the margin
                // against the best genuinely different executable.
                var rival = result.Candidates.Skip(1).FirstOrDefault(c => !SameFamily(result.Chosen, c));
                if (rival == null)
                {
                    result.Confidence = Confidence.High;
                    return result;
                }

                var margin = result.Candidates[0].Score - rival.Score;
                result.Confidence = margin >= 40 ? Confidence.High : margin >= 15 ? Confidence.Medium : Confidence.Low;
            }

            return result;
        }

        private static void Score(ExeCandidate c, string gameName, string root)
        {
            var dir = Path.GetDirectoryName(c.FullPath);
            var stem = Path.GetFileNameWithoutExtension(c.FullPath);
            var pe = PeInfo.Read(c.FullPath);

            // --- version info based rejection
            var desc = (pe.FileDescription + " " + pe.ProductName).ToLowerInvariant();
            if (Regex.IsMatch(desc, @"uninstall|redistributable|self-extract|installer|crash ?report|crash ?handler|setup/uninstall"))
            {
                c.Rejected = true;
                c.RejectReason = Regex.IsMatch(desc, "crash") ? "crash handler (version info)" : "installer (version info)";
                return;
            }

            // --- name similarity (file name, then version-info names)
            var cleanStem = NoiseForName.Replace(stem, "");
            if (string.IsNullOrWhiteSpace(cleanStem)) cleanStem = stem;
            var simExe = NameTools.Similarity(gameName, cleanStem);
            // "Blitzkrieg Map Editor" names the game but describes a tool: such version info only counts half
            double VersionInfoSim(string text, double weight) =>
                text.Length == 0 ? 0 : weight * (ToolWords.IsMatch(text) ? 0.5 : 1.0) * NameTools.Similarity(gameName, text);
            var simProduct = VersionInfoSim(pe.ProductName, 0.9);
            var simDesc = VersionInfoSim(pe.FileDescription, 0.85);
            var sim = Math.Max(simExe, Math.Max(simProduct, simDesc));
            var simSource = sim == simExe ? "file name" : sim == simProduct ? "product name" : "description";
            c.Add(sim * 100, $"name match {sim:0.00} ({simSource})");

            if (GenericGameNames.Contains(cleanStem))
            {
                c.Add(12, "generic game exe name");
            }

            // --- engine structure
            if (Directory.Exists(Path.Combine(dir, stem + "_Data")))
            {
                c.Add(60, "Unity player (has _Data folder)");
            }

            if (Directory.Exists(Path.Combine(dir, stem, "Binaries")))
            {
                c.IsUnrealStub = true;
                c.Add(70, "Unreal root launcher (matching project folder)");
            }
            else if (Directory.Exists(Path.Combine(dir, "Engine")) && HasUnrealProject(dir))
            {
                c.IsUnrealStub = true;
                c.Add(45, "Unreal root launcher");
            }

            if (Regex.IsMatch(stem, @"-(Win64|Win32|WinGDK|WinGRTS)-Shipping$", Opt) ||
                (Regex.IsMatch(stem, "-Shipping$", Opt) && c.RelativePath.IndexOf("Binaries", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                c.IsUnrealShipping = true;
            }

            // --- PE header
            if (pe.IsValidPe)
            {
                if (pe.Subsystem == PeSubsystem.Console) c.Add(-30, "console application");
                else if (pe.Subsystem == PeSubsystem.Gui) c.Add(5, "GUI application");
                if (pe.Is64Bit) c.Add(8, "64-bit");
            }
            else
            {
                c.Add(-15, "not a readable PE file");
            }

            // --- location
            c.Add(-6 * c.Depth, $"depth {c.Depth}");

            var segments = c.RelativePath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            var dirSegments = segments.Take(segments.Length - 1).ToList();
            foreach (var seg in dirSegments)
            {
                if (PenalisedDirs.Contains(seg))
                {
                    // the Unreal "Engine" folder is expected; everything in it is tooling
                    c.Add(seg.Equals("engine", StringComparison.OrdinalIgnoreCase) ? -40 : -25, $"inside '{seg}' folder");
                }
            }

            var parentName = Path.GetFileName(dir);
            if (Bit32Dirs.Contains(parentName))
            {
                var grand = Path.GetDirectoryName(dir);
                if (grand != null && Bit64Dirs.Any(b => Directory.Exists(Path.Combine(grand, b))))
                {
                    c.Add(-20, "32-bit build with a 64-bit build alongside");
                }
            }

            // --- name-based penalties (each category once)
            foreach (var penalty in NamePenalties)
            {
                if (penalty.Pattern.IsMatch(stem))
                {
                    c.Add(penalty.Points, penalty.Reason);
                }
            }

            if (pe.FileDescription.Length > 0 && Regex.IsMatch(pe.FileDescription, @"\b(launcher|updater|configurat|settings|editor|server)\b", Opt)
                && !Regex.IsMatch(stem, "launcher|updat|config|settings|editor|server", Opt))
            {
                c.Add(-25, "version info says tool/launcher");
            }

            // --- size: real game binaries are big, tools are small (structural bonuses cover tiny stubs)
            var mb = c.Size / (1024.0 * 1024.0);
            c.Add(Math.Min(15, 3 * Math.Log(1 + mb, 2)), "size");
        }

        private static readonly Regex BitnessSuffix = new Regex(@"^[-_ .]?(x?64|x?86|32|64bit|32bit)$", Opt);

        /// <summary>Same program in another build flavour: "TS4_x64" / "TS4_DX9_x64", "Diablo III" / "Diablo III64".</summary>
        private static bool SameFamily(ExeCandidate a, ExeCandidate b)
        {
            var sa = Path.GetFileNameWithoutExtension(a.FullPath);
            var sb = Path.GetFileNameWithoutExtension(b.FullPath);
            if (sa.Equals(sb, StringComparison.OrdinalIgnoreCase)) return true;

            var ca = NoiseForName.Replace(sa, "");
            var cb = NoiseForName.Replace(sb, "");
            if (ca.Length > 0 && ca.Equals(cb, StringComparison.OrdinalIgnoreCase)) return true;

            var shorter = sa.Length <= sb.Length ? sa : sb;
            var longer = sa.Length <= sb.Length ? sb : sa;
            return longer.StartsWith(shorter, StringComparison.OrdinalIgnoreCase) && BitnessSuffix.IsMatch(longer.Substring(shorter.Length));
        }

        private static bool IsSuffixVariant(string stem, string baseStem)
        {
            return stem.Length > baseStem.Length + 1 &&
                   stem.StartsWith(baseStem, StringComparison.OrdinalIgnoreCase) &&
                   "-_ .".IndexOf(stem[baseStem.Length]) >= 0;
        }

        private static bool HasUnrealProject(string dir)
        {
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    if (Path.GetFileName(sub).Equals("Engine", StringComparison.OrdinalIgnoreCase)) continue;
                    var bin = Path.Combine(sub, "Binaries", "Win64");
                    if (Directory.Exists(bin) && Directory.EnumerateFiles(bin, "*-Shipping.exe").Any())
                    {
                        return true;
                    }
                }
            }
            catch (Exception)
            {
            }

            return false;
        }

        private static IEnumerable<ExeCandidate> EnumerateExecutables(string root, ScanOptions options)
        {
            var found = 0;
            var stack = new Stack<KeyValuePair<string, int>>();
            stack.Push(new KeyValuePair<string, int>(root, 0));
            while (stack.Count > 0 && found < options.MaxExecutables)
            {
                var top = stack.Pop();
                var dir = top.Key;
                var depth = top.Value;
                string[] files;
                string[] subDirs;
                try
                {
                    files = Directory.GetFiles(dir, "*.exe");
                    subDirs = depth < options.MaxDepth ? Directory.GetDirectories(dir) : new string[0];
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (var f in files)
                {
                    if (!f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue; // "*.exe" also matches ".exe~" style 8.3 names
                    long size = 0;
                    try { size = new FileInfo(f).Length; } catch (Exception) { }
                    found++;
                    yield return new ExeCandidate
                    {
                        FullPath = f,
                        RelativePath = MakeRelative(root, f),
                        Depth = depth,
                        Size = size
                    };
                }

                foreach (var sd in subDirs)
                {
                    try
                    {
                        var attr = File.GetAttributes(sd);
                        if ((attr & FileAttributes.ReparsePoint) != 0) continue;
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    if (RejectDirs.Contains(Path.GetFileName(sd))) continue;
                    stack.Push(new KeyValuePair<string, int>(sd, depth + 1));
                }
            }
        }

        public static string MakeRelative(string root, string path)
        {
            root = root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path.Substring(root.Length) : path;
        }
    }
}
