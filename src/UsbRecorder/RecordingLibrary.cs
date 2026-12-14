namespace UsbRecorder;

internal sealed record LibraryScan(string[] Directories, bool Limited);
internal sealed record PlaybackItem(string Directory, string Title)
{
    public override string ToString() => Title;
    internal static PlaybackItem FromDirectory(string directory)
    {
        var state = Store.Read<SessionState>(Path.Combine(directory, "session.json"));
        var config = Store.Read<SessionConfig>(Path.Combine(directory, "config.json"));
        string source = config?.Camera.Id == CaptureDevice.Demo.Id ? "演示录像" : config?.Camera.Name ?? "录像";
        string time = state?.StartedAt.LocalDateTime.ToString("MM-dd HH:mm:ss") ?? Path.GetFileName(directory);
        return new(directory, $"{time}  ·  {source}");
    }
}

internal static class RecordingLibrary
{
    public static LibraryScan Discover(IEnumerable<string> roots, IEnumerable<string> known)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Path, int Depth)>();
        bool limited = false;
        foreach (string path in known) TryAdd(path);
        foreach (string root in roots.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
            try { queue.Enqueue((Path.GetFullPath(root), 0)); } catch { }
        while (queue.Count > 0)
        {
            var (dir, depth) = queue.Dequeue();
            if (!visited.Add(dir)) continue;
            if (visited.Count > 5000) { limited = true; break; }
            try
            {
                if (!Directory.Exists(dir) || (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                if (TryAdd(dir)) continue;
                if (depth >= 5) { if (Directory.EnumerateDirectories(dir).Any()) limited = true; continue; }
                foreach (string child in Directory.EnumerateDirectories(dir))
                {
                    if (visited.Count + queue.Count >= 5000) { limited = true; break; }
                    queue.Enqueue((child, depth + 1));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return new(found.OrderByDescending(x => Store.Read<SessionState>(Path.Combine(x, "session.json"))?.StartedAt ?? new DateTimeOffset(Directory.GetLastWriteTimeUtc(x))).ToArray(), limited);

        bool TryAdd(string path)
        {
            try
            {
                string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (!Directory.Exists(dir) || (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return false;
                if (!Directory.EnumerateFiles(dir, "part_*.ts").Any())
                {
                    var state = Store.Read<SessionState>(Path.Combine(dir, "session.json"));
                    var config = Store.Read<SessionConfig>(Path.Combine(dir, "config.json"));
                    if (state is null || config is null || string.IsNullOrWhiteSpace(config.Ffmpeg)) return false;
                }
                found.Add(dir); return true;
            }
            catch { return false; }
        }
    }
}

internal static class VideoTransform
{
    public static string Filter(bool mirror, int rotation)
    {
        var filters = new List<string>();
        switch (rotation)
        {
            case 90: filters.Add("transpose=clock"); break;
            case 180: filters.AddRange(["hflip", "vflip"]); break;
            case 270: filters.Add("transpose=cclock"); break;
        }
        if (mirror) filters.Add("hflip");
        return string.Join(',', filters);
    }
    public static string With(string prefix, string suffix) => prefix.Length == 0 ? suffix : prefix + "," + suffix;
}
