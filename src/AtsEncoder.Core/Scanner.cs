namespace AtsEncoder.Core;

public sealed record ScanResult(IReadOnlyList<string> Files, int UnreadableFolders);

/// <summary>Finds videos in the paths given. Skips folders it can't read and never follows junctions or links.</summary>
public static class Scanner
{
    public static ScanResult Scan(IEnumerable<string> paths, bool includeSubfolders, CancellationToken ct = default)
    {
        var files = new List<string>();
        int unreadable = 0;
        foreach (var raw in paths)
        {
            ct.ThrowIfCancellationRequested();
            string path;
            try { path = Path.GetFullPath(raw.Trim().Trim('"')); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { continue; }

            if (File.Exists(path))
            {
                if (OutputNamer.IsVideo(path)) files.Add(path);
                continue;
            }
            if (!Directory.Exists(path)) continue;

            var stack = new Stack<string>();
            stack.Push(path);
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var dir = stack.Pop();
                try
                {
                    files.AddRange(Directory.EnumerateFiles(dir).Where(OutputNamer.IsVideo).Order(StringComparer.CurrentCultureIgnoreCase));
                    if (!includeSubfolders) continue;
                    foreach (var sub in Directory.EnumerateDirectories(dir).Order(StringComparer.CurrentCultureIgnoreCase).Reverse())
                    {
                        var attr = File.GetAttributes(sub);
                        if ((attr & FileAttributes.ReparsePoint) != 0) continue;
                        stack.Push(sub);
                    }
                }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException)
                {
                    unreadable++;
                    Log.Write($"Folder could not be read: {dir} ({e.Message})");
                }
            }
        }
        return new ScanResult(files, unreadable);
    }
}
