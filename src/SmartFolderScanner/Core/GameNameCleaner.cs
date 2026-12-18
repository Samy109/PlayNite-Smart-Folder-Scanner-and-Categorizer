namespace SmartFolderScanner.Core
{
    /// <summary>
    /// Turns a game folder name into a display name. The folder name is the source of truth; the Rust engine only
    /// strips release-group / repack / version noise.
    /// </summary>
    public static class GameNameCleaner
    {
        public static string Clean(string folderName)
        {
            if (string.IsNullOrWhiteSpace(folderName)) return folderName;
            return RustEngine.Call<NameReply>("clean-name", "--text", folderName).Name;
        }
    }
}
