namespace SmartFolderScanner.Core
{
    /// <summary>
    /// Removes Windows' "Mark of the Web" (the Zone.Identifier alternate data stream that downloads carry) from every
    /// file in a game folder, which is what Explorer's "Unblock" does. Done by the Rust engine.
    /// </summary>
    public static class Unblocker
    {
        public sealed class Result
        {
            public int FilesChecked;
            public int Unblocked;
            public int Failed;
        }

        public static Result UnblockFolder(string root)
        {
            var result = new Result();
            if (string.IsNullOrEmpty(root) || !System.IO.Directory.Exists(root)) return result;
            var r = RustEngine.Call<UnblockReply>("unblock", "--folder", root);
            result.FilesChecked = r.FilesChecked;
            result.Unblocked = r.Unblocked;
            result.Failed = r.Failed;
            return result;
        }
    }
}
