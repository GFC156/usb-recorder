using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace UsbRecorder;

public sealed record CaptureDevice(string Name, string Id, bool IsAudio = false)
{
    public override string ToString() => Name;
    public static readonly CaptureDevice Demo = new("演示信号（测试用，无摄像头）", "__demo__");
    public static readonly CaptureDevice Silent = new("不录声音", "");
}

public sealed record CaptureMode(string Size, string Fps, string Format, bool Compressed)
{
    public override string ToString() => Size.Length == 0 ? "自动（使用设备默认格式）" : $"{Size.Replace("x", " × ")}  ·  {Fps} fps  ·  {Format}";
    public static readonly CaptureMode Auto = new("", "", "", false);
}

public sealed class UserSettings
{
    public string OutputRoot { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "USB录像");
    public string CameraId { get; set; } = "";
    public string AudioId { get; set; } = "__auto__";
    public int PreferencesVersion { get; set; }
    public bool ModeChosen { get; set; }
    public int SegmentSeconds { get; set; } = 60;
    public int Crf { get; set; } = 23;
    public CaptureMode Mode { get; set; } = CaptureMode.Auto;
    public List<string> RecentSessions { get; set; } = [];
    public List<string> LibraryRoots { get; set; } = [];
    public bool Mirror { get; set; }
    public int Rotation { get; set; }
}

public sealed class SessionConfig
{
    public string Ffmpeg { get; set; } = "";
    public CaptureDevice Camera { get; set; } = CaptureDevice.Demo;
    public CaptureDevice Audio { get; set; } = CaptureDevice.Silent;
    public CaptureMode Mode { get; set; } = CaptureMode.Auto;
    public int SegmentSeconds { get; set; } = 60;
    public int Crf { get; set; } = 23;
    public bool Preview { get; set; } = true;
    public bool Mirror { get; set; }
    public int Rotation { get; set; }
    public bool TestAudio { get; set; }
    public bool IsVerification { get; set; }
    public double? TestDuration { get; set; }
    public long MinimumFreeBytes { get; set; } = 256L * 1024 * 1024;
}

public sealed class SessionState
{
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? EndedAt { get; set; }
    public string Status { get; set; } = "starting";
    public string Note { get; set; } = "正在打开设备…";
    public int WorkerPid { get; set; }
    public DateTimeOffset WorkerStartedAt { get; set; }
    public int FfmpegPid { get; set; }
    public DateTimeOffset? FfmpegStartedAt { get; set; }
    public double MediaSeconds { get; set; }
    public int SegmentCount { get; set; }
    public long Bytes { get; set; }
    public string Speed { get; set; } = "";
    public int PauseCount { get; set; }
    public DateTimeOffset? PausedAt { get; set; }
    public int? ExitCode { get; set; }
    public bool IsFinal => Status is "finished" or "interrupted" or "error";
}

internal static class Store
{
    public static string DataRoot { get; private set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UsbRecorder");
    internal static void UseVerificationRoot(string directory) { DataRoot = Path.GetFullPath(directory); Directory.CreateDirectory(DataRoot); }
    public static string ActivePath => Path.Combine(DataRoot, "active-session.json");
    public static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    public static T? Read<T>(string file)
    {
        try { using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return JsonSerializer.Deserialize<T>(stream, JsonOptions); }
        catch { return default; }
    }

    public static void Write<T>(string file, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(stream, value, JsonOptions); stream.Flush(true); }
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(temp, file, true); break; }
                catch (Exception e) when (attempt < 5 && e is IOException or UnauthorizedAccessException) { Thread.Sleep(40 * (attempt + 1)); }
            }
        }
        finally { try { File.Delete(temp); } catch { } }
    }

    public static UserSettings LoadSettings()
    {
        var settings = Read<UserSettings>(Path.Combine(DataRoot, "settings.json")) ?? new();
        if (settings.PreferencesVersion < 2) { settings.AudioId = "__auto__"; settings.ModeChosen = false; settings.PreferencesVersion = 2; }
        return settings;
    }
    public static void SaveSettings(UserSettings settings) => Write(Path.Combine(DataRoot, "settings.json"), settings);
    public static long? FreeBytes(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; } catch { return null; }
    }
    public static bool ProcessAlive(int pid, DateTimeOffset? started)
    {
        if (pid <= 0 || started is null) return false;
        try { using var p = Process.GetProcessById(pid); return !p.HasExited && Math.Abs((p.StartTime.ToUniversalTime() - started.Value.UtcDateTime).TotalSeconds) < 2; } catch { return false; }
    }
    public static bool WorkerAlive(SessionState? s) => s is not null && ProcessAlive(s.WorkerPid, s.WorkerStartedAt);
    public static bool CaptureAlive(SessionState? s) => s is not null && ProcessAlive(s.FfmpegPid, s.FfmpegStartedAt);
    public static string[] Segments(string dir) => Directory.Exists(dir) ? Directory.GetFiles(dir, "part_*.ts").Order(StringComparer.Ordinal).ToArray() : [];
    public static (int Count, long Bytes) Measure(string dir)
    {
        int count = 0; long bytes = 0;
        foreach (var f in Segments(dir)) { try { var n = new FileInfo(f).Length; if (n > 0) { count++; bytes += n; } } catch { } }
        return (count, bytes);
    }
    public static string Size(long bytes) => bytes >= 1024L * 1024 * 1024 ? $"{bytes / (1024d * 1024 * 1024):F2} GB" : $"{bytes / (1024d * 1024):F1} MB";
    public static string Duration(double seconds) { var t = TimeSpan.FromSeconds(Math.Max(0, seconds)); return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}"; }
    public static string Tail(string file, int max = 3500)
    {
        try
        {
            using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            f.Seek(Math.Max(0, f.Length - max * 4), SeekOrigin.Begin);
            using var r = new StreamReader(f, Encoding.UTF8); string t = r.ReadToEnd(); return t.Length > max ? t[^max..] : t;
        } catch { return "日志暂不可读。"; }
    }
}
