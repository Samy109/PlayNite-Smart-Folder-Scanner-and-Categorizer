using System;
using System.Collections.Generic;
using System.Linq;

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

        public override string ToString() => $"{RelativePath} ({Score:0})";

        internal static ExeCandidate From(ExeDto d)
        {
            if (d == null) return null;
            var c = new ExeCandidate
            {
                FullPath = d.FullPath,
                RelativePath = d.RelativePath,
                Depth = d.Depth,
                Size = d.Size,
                Score = d.Score,
                Rejected = d.Rejected,
                RejectReason = d.RejectReason
            };
            if (d.Reasons != null) c.Reasons.AddRange(d.Reasons);
            return c;
        }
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

        internal static GameScanResult From(ScanResultDto d)
        {
            return new GameScanResult
            {
                FolderPath = d.FolderPath,
                FolderName = d.FolderName,
                Name = d.Name,
                Status = (ScanStatus)Enum.Parse(typeof(ScanStatus), d.Status),
                Confidence = (Confidence)Enum.Parse(typeof(Confidence), d.Confidence),
                Chosen = ExeCandidate.From(d.Chosen),
                Candidates = (d.Candidates ?? new List<ExeDto>()).Select(ExeCandidate.From).ToList(),
                RejectedCandidates = (d.RejectedCandidates ?? new List<ExeDto>()).Select(ExeCandidate.From).ToList()
            };
        }
    }

    public sealed class ScanOptions
    {
        public int MaxDepth { get; set; } = 6;
    }

    /// <summary>Picks the single executable that starts the game inside a game folder. The scoring is done by the Rust engine.</summary>
    public static class ExecutableScanner
    {
        public static GameScanResult ScanGameFolder(string folderPath, string gameName = null, ScanOptions options = null)
        {
            options = options ?? new ScanOptions();
            var args = new List<string> { "scan-folder", "--folder", folderPath.TrimEnd('\\', '/'), "--max-depth", options.MaxDepth.ToString() };
            if (gameName != null)
            {
                args.Add("--name");
                args.Add(gameName);
            }

            var reply = RustEngine.Call<ScanFolderReply>(args.ToArray());
            if (reply.Result == null) throw new InvalidOperationException("Smart Folder Scanner engine returned no result.");
            return GameScanResult.From(reply.Result);
        }
    }
}
