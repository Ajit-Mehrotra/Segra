namespace Segra.Backend.Shared
{
    public static class PathUtils
    {
        // Paths cross JSON boundaries (metadata, settings, WebSocket) and end up in logs,
        // so they're standardized on forward slashes. The few consumers that require
        // backslashes (e.g. explorer.exe /select) convert at the call site.
        public static string Normalize(string path)
        {
            return string.IsNullOrEmpty(path) ? path : path.Replace('\\', '/');
        }

        public static string? NormalizeOrNull(string? path)
        {
            return string.IsNullOrEmpty(path) ? path : path.Replace('\\', '/');
        }

        public static string Combine(string path1, string path2)
        {
            return Normalize(Path.Combine(path1, path2));
        }

        public static string Combine(string path1, string path2, string path3)
        {
            return Normalize(Path.Combine(path1, path2, path3));
        }

        public static string Combine(string path1, string path2, string path3, string path4)
        {
            return Normalize(Path.Combine(path1, path2, path3, path4));
        }

        /// <summary>
        /// Returns <paramref name="filePath"/> if unused, otherwise appends <c>_1</c>, <c>_2</c>, ...
        /// before the extension until neither the target path nor a <c>.partial</c> temp sibling exists.
        /// </summary>
        public static string GetUniqueFilePath(string filePath)
        {
            string directory = Path.GetDirectoryName(filePath) ?? string.Empty;
            string name = Path.GetFileNameWithoutExtension(filePath);
            string extension = Path.GetExtension(filePath);
            string candidate = Normalize(filePath);
            for (int i = 1; File.Exists(candidate) || File.Exists(candidate + ".partial"); i++)
                candidate = Combine(directory, $"{name}_{i}{extension}");
            return candidate;
        }
    }
}
