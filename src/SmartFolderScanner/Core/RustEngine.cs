using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace SmartFolderScanner.Core
{
    /// <summary>
    /// The only bridge to the Rust engine (smart-folder-scanner.exe, shipped next to this assembly).
    /// Playnite can only load .NET extensions, so everything that decides anything (exe scoring, name cleaning,
    /// Steam matching, categories, unblocking) lives in Rust; this class just talks to one long-lived
    /// <c>smart-folder-scanner serve</c> process: one JSON array of CLI arguments in per line, one JSON document out.
    /// </summary>
    internal static class RustEngine
    {
        public const int ProtocolVersion = 1;
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(3);
        private static readonly object Gate = new object();
        private static Process process;
        private static StreamWriter input;
        private static StreamReader output;

        public static string ExePath =>
            Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? ".", "smart-folder-scanner.exe");

        /// <summary>Runs one command and parses its JSON answer. Throws if the engine reports an error.</summary>
        public static T Call<T>(params string[] args) where T : class, IEngineReply
        {
            var reply = Parse<T>(CallRaw(args));
            if (!string.IsNullOrEmpty(reply.Error))
            {
                throw new InvalidOperationException("Smart Folder Scanner engine: " + reply.Error);
            }

            return reply;
        }

        public static string CallRaw(params string[] args)
        {
            var request = JsonArray(args);
            lock (Gate)
            {
                // one retry: the engine may have been killed (or crashed) since the last call
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        EnsureStarted();
                        input.WriteLine(request);
                        input.Flush();
                        var read = output.ReadLineAsync();
                        if (!read.Wait(RequestTimeout))
                        {
                            Stop();
                            throw new TimeoutException("The Smart Folder Scanner engine did not answer in time.");
                        }

                        if (read.Result == null) throw new IOException("The Smart Folder Scanner engine closed unexpectedly.");
                        return read.Result;
                    }
                    catch (Exception e) when (attempt == 0 && !(e is TimeoutException))
                    {
                        Stop();
                    }
                }
            }
        }

        public static void Shutdown()
        {
            lock (Gate) Stop();
        }

        private static void EnsureStarted()
        {
            if (process != null && !process.HasExited) return;
            Stop();
            if (!File.Exists(ExePath))
            {
                throw new FileNotFoundException("smart-folder-scanner.exe is missing next to the extension.", ExePath);
            }

            var psi = new ProcessStartInfo(ExePath, "serve")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                WorkingDirectory = Path.GetDirectoryName(ExePath) ?? "."
            };
            process = Process.Start(psi);
            process.ErrorDataReceived += (s, e) => { }; // never let stderr fill up and block the engine
            process.BeginErrorReadLine();
            input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = false, NewLine = "\n" };
            output = process.StandardOutput;
        }

        private static void Stop()
        {
            try { input?.Dispose(); } catch (Exception) { }
            try
            {
                if (process != null && !process.HasExited) process.Kill();
            }
            catch (Exception)
            {
            }

            try { process?.Dispose(); } catch (Exception) { }
            process = null;
            input = null;
            output = null;
        }

        private static string JsonArray(string[] args)
        {
            var sb = new StringBuilder("[");
            for (var i = 0; i < args.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"');
                foreach (var c in args[i] ?? "")
                {
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                            else sb.Append(c);
                            break;
                    }
                }

                sb.Append('"');
            }

            return sb.Append(']').ToString();
        }

        internal static T Parse<T>(string json) where T : class
        {
            var ser = new DataContractJsonSerializer(typeof(T));
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                return (T)ser.ReadObject(ms);
            }
        }
    }

    internal interface IEngineReply
    {
        string Error { get; }
    }

    // ---- wire types: the serde forms of the Rust structs (snake_case) ----------------------------------

    [DataContract]
    internal sealed class ExeDto
    {
        [DataMember(Name = "full_path")] public string FullPath { get; set; }
        [DataMember(Name = "relative_path")] public string RelativePath { get; set; }
        [DataMember(Name = "depth")] public int Depth { get; set; }
        [DataMember(Name = "size")] public long Size { get; set; }
        [DataMember(Name = "score")] public double Score { get; set; }
        [DataMember(Name = "rejected")] public bool Rejected { get; set; }
        [DataMember(Name = "reject_reason")] public string RejectReason { get; set; }
        [DataMember(Name = "reasons")] public List<string> Reasons { get; set; }
    }

    [DataContract]
    internal sealed class ScanResultDto
    {
        [DataMember(Name = "folder_path")] public string FolderPath { get; set; }
        [DataMember(Name = "folder_name")] public string FolderName { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "status")] public string Status { get; set; }
        [DataMember(Name = "confidence")] public string Confidence { get; set; }
        [DataMember(Name = "chosen")] public ExeDto Chosen { get; set; }
        [DataMember(Name = "candidates")] public List<ExeDto> Candidates { get; set; }
        [DataMember(Name = "rejected_candidates")] public List<ExeDto> RejectedCandidates { get; set; }
    }

    [DataContract]
    internal sealed class ScanFolderReply : IEngineReply
    {
        [DataMember(Name = "error")] public string Error { get; set; }
        [DataMember(Name = "protocol")] public int Protocol { get; set; }
        [DataMember(Name = "result")] public ScanResultDto Result { get; set; }
    }

    [DataContract]
    internal sealed class NameReply : IEngineReply
    {
        [DataMember(Name = "error")] public string Error { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
    }

    [DataContract]
    internal sealed class CategoriesReply : IEngineReply
    {
        [DataMember(Name = "error")] public string Error { get; set; }
        [DataMember(Name = "categories")] public List<string> Categories { get; set; }
    }

    [DataContract]
    internal sealed class AppDto
    {
        [DataMember(Name = "app_id")] public int AppId { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "cover_url")] public string CoverUrl { get; set; }
        [DataMember(Name = "background_url")] public string BackgroundUrl { get; set; }
        [DataMember(Name = "icon_url")] public string IconUrl { get; set; }
        [DataMember(Name = "short_description")] public string ShortDescription { get; set; }
        [DataMember(Name = "developers")] public List<string> Developers { get; set; }
        [DataMember(Name = "publishers")] public List<string> Publishers { get; set; }
        [DataMember(Name = "genres")] public List<string> Genres { get; set; }
        [DataMember(Name = "tags")] public List<string> Tags { get; set; }
        [DataMember(Name = "release_date")] public long? ReleaseDate { get; set; }
    }

    [DataContract]
    internal sealed class SteamReply : IEngineReply
    {
        [DataMember(Name = "error")] public string Error { get; set; }
        [DataMember(Name = "found")] public bool Found { get; set; }
        [DataMember(Name = "score")] public double Score { get; set; }
        [DataMember(Name = "app")] public AppDto App { get; set; }
    }

    [DataContract]
    internal sealed class UnblockReply : IEngineReply
    {
        [DataMember(Name = "error")] public string Error { get; set; }
        [DataMember(Name = "files_checked")] public int FilesChecked { get; set; }
        [DataMember(Name = "unblocked")] public int Unblocked { get; set; }
        [DataMember(Name = "failed")] public int Failed { get; set; }
    }

    [DataContract]
    internal sealed class OkReply : IEngineReply
    {
        [DataMember(Name = "error")] public string Error { get; set; }
        [DataMember(Name = "ok")] public bool Ok { get; set; }
    }
}
