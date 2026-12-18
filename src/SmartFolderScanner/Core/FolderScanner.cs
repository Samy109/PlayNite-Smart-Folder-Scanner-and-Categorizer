using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;

namespace SmartFolderScanner.Core
{
    [DataContract]
    internal sealed class FoldersReply : IEngineReply
    {
        [DataMember(Name = "error")] public string Error { get; set; }
        [DataMember(Name = "folders")] public List<string> Folders { get; set; }
    }

    /// <summary>Treats every immediate sub-folder of a library root as one game (listing done by the Rust engine).</summary>
    public static class FolderScanner
    {
        public static IEnumerable<string> GameFolders(string root, IEnumerable<string> ignoredNames = null)
        {
            if (string.IsNullOrWhiteSpace(root) || !System.IO.Directory.Exists(root))
            {
                return Enumerable.Empty<string>();
            }

            var ignored = string.Join(",", (ignoredNames ?? Enumerable.Empty<string>()).Select(s => s.Replace(",", " ").Replace(";", " ")));
            var reply = RustEngine.Call<FoldersReply>("folders", "--root", root.TrimEnd('\\', '/'), "--ignore", ignored);
            return reply.Folders ?? new List<string>();
        }
    }
}
