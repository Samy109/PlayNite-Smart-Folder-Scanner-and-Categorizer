using System.Collections.Generic;
using System.Linq;

namespace SmartFolderScanner.Core
{
    /// <summary>
    /// Turns Steam user tags (vote-ordered) or IGDB genres/themes into a short list of descriptive categories,
    /// in one shared vocabulary. The vocabulary and filtering live in the Rust engine.
    /// </summary>
    public static class CategoryBuilder
    {
        /// <param name="ranked">Most relevant first (Steam tags are already vote-ordered; IGDB: genres then themes).</param>
        public static List<string> Build(IEnumerable<string> ranked, int max)
        {
            var tags = (ranked ?? Enumerable.Empty<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Replace("|", " ")).ToList();
            if (tags.Count == 0) return new List<string>();
            return RustEngine.Call<CategoriesReply>("categories", "--max", max.ToString(), "--tags", string.Join("|", tags)).Categories
                   ?? new List<string>();
        }
    }
}
