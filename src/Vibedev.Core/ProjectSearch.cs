using System.Collections.Concurrent;

namespace Vibedev.Core;

public enum ProjectSearchMode { Both, Contents, FileNames }

public sealed record ProjectSearchHit(string FilePath, string RelativePath, int Line, int Column, int Length, string Preview)
{
    public string Location => Line > 0 ? $"{RelativePath}:{Line}" : RelativePath;
}

public sealed record ProjectSearchResult(IReadOnlyList<ProjectSearchHit> Hits, int FilesSearched, bool Truncated, IReadOnlyList<string> Warnings);

public static class ProjectSearch
{
    public const int ResultLimit = 500;
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase) { ".git", ".vs", "bin", "obj", "node_modules" };
    private static readonly ConcurrentDictionary<string, Task<IReadOnlyList<string>>> FileLists = new(StringComparer.OrdinalIgnoreCase);

    public static Task<ProjectSearchResult> FindAsync(string root, string query, ProjectSearchMode mode = ProjectSearchMode.Both,
        IReadOnlyDictionary<string, string>? buffers = null, CancellationToken cancellation = default)
        => Task.Run(async () =>
        {
            cancellation.ThrowIfCancellationRequested();
            List<ProjectSearchHit> hits = []; List<string> warnings = [];
            if (string.IsNullOrWhiteSpace(query)) return new ProjectSearchResult(hits, 0, false, warnings);
            root = Path.GetFullPath(root);
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
            var files = await CandidatesAsync(root, warnings, cancellation);
            var searched = 0; var linkedFolders = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in files)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!File.Exists(path) || LinkedPath(root, path, linkedFolders)) continue;
                var relative = Path.GetRelativePath(root, path);
                if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(Excluded.Contains)) continue;
                searched++;
                if (mode != ProjectSearchMode.Contents && relative.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    hits.Add(new(path, relative, 0, 0, query.Length, "Filename match"));
                    if (hits.Count >= ResultLimit) return new(hits, searched, true, warnings);
                }
                if (mode == ProjectSearchMode.FileNames) continue;
                string text;
                try
                {
                    text = buffers is not null && buffers.TryGetValue(path, out var buffer) ? buffer : (await TextFile.OpenAsync(path)).Text;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Binary/oversized files are expected in projects; unreadable files remain visible in warnings.
                    if (ex is UnauthorizedAccessException) warnings.Add($"{relative}: {ex.Message}");
                    continue;
                }
                using var reader = new StringReader(text);
                var lineNumber = 0;
                while (reader.ReadLine() is { } line)
                {
                    cancellation.ThrowIfCancellationRequested(); lineNumber++;
                    var start = 0;
                    while (start <= line.Length && line.IndexOf(query, start, StringComparison.OrdinalIgnoreCase) is var index && index >= 0)
                    {
                        var previewStart = Math.Max(0, index - 45);
                        var preview = (previewStart > 0 ? "…" : "") + line.Substring(previewStart, Math.Min(220, line.Length - previewStart)).Trim();
                        hits.Add(new(path, relative, lineNumber, index + 1, query.Length, preview));
                        if (hits.Count >= ResultLimit) return new(hits, searched, true, warnings);
                        start = index + query.Length;
                    }
                }
            }
            return new(hits, searched, false, warnings);
        }, cancellation);

    /// <summary>Project files as relative paths, skipping excluded folders and directory links.
    /// Cached per root (case-insensitive) until <see cref="InvalidateFiles"/>; a failed listing is not cached.</summary>
    public static async Task<IReadOnlyList<string>> ListFilesAsync(string root, CancellationToken cancellation = default)
    {
        root = CacheKey(root);
        var listing = FileLists.GetOrAdd(root, static key => Task.Run(() => ListUncachedAsync(key)));
        try { return await listing.WaitAsync(cancellation); }
        catch when (listing.IsFaulted || listing.IsCanceled) { FileLists.TryRemove(new(root, listing)); throw; }
    }
    /// <summary>Drops the cached <see cref="ListFilesAsync"/> result for a root whose files were created, deleted or renamed.</summary>
    public static void InvalidateFiles(string root) => FileLists.TryRemove(CacheKey(root), out _);
    private static string CacheKey(string root) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    private static async Task<IReadOnlyList<string>> ListUncachedAsync(string root)
    {
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        var files = await CandidatesAsync(root, [], CancellationToken.None);
        var linkedFolders = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        return files.Where(p => File.Exists(p) && !LinkedPath(root, p, linkedFolders)).Select(p => Path.GetRelativePath(root, p))
            .Where(r => !r.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(Excluded.Contains)).ToArray();
    }

    private static async Task<IReadOnlyList<string>> CandidatesAsync(string root, List<string> warnings, CancellationToken cancellation)
    {
        try
        {
            var git = await ProcessRunner.RunAsync(new("git", ["ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", "."], root), cancellation: cancellation);
            if (git.Success)
                return git.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(p => Path.GetFullPath(p, root))
                    .Where(p => Inside(root, p)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (System.ComponentModel.Win32Exception) { /* Non-Git folders still support search. */ }
        List<string> files = [];
        Stack<string> pending = new(); pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                files.AddRange(Directory.EnumerateFiles(folder));
                foreach (var child in Directory.EnumerateDirectories(folder))
                    if (!Excluded.Contains(Path.GetFileName(child)) && (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Push(child);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { warnings.Add($"{folder}: {ex.Message}"); }
        }
        return files.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private static bool Inside(string root, string path) => Path.GetRelativePath(root, path) is var relative
        && !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    /// <summary>True when the path or a folder between it and root is a link (or unreadable). Folder results are memoized in
    /// <paramref name="linkedFolders"/> so one listing checks each folder once, not once per file.</summary>
    private static bool LinkedPath(string root, string path, Dictionary<string, bool> linkedFolders)
    {
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) return false;
        try { if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        return LinkedFolder(root, Path.GetDirectoryName(path), linkedFolders);
    }
    private static bool LinkedFolder(string root, string? folder, Dictionary<string, bool> linkedFolders)
    {
        if (string.IsNullOrEmpty(folder)) return true;
        if (string.Equals(folder, root, StringComparison.OrdinalIgnoreCase)) return false;
        if (linkedFolders.TryGetValue(folder, out var known)) return known;
        bool linked;
        try { linked = (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 || LinkedFolder(root, Path.GetDirectoryName(folder), linkedFolders); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { linked = true; }
        return linkedFolders[folder] = linked;
    }
}
