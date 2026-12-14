using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace UsbRecorder;

internal static class Ffmpeg
{
    public static string? Find(string name = "ffmpeg.exe")
    {
        if (name == "ffmpeg.exe" && BundledEngine.Find() is string bundled) return bundled;
        var paths = new[] { Path.Combine(AppContext.BaseDirectory, "ffmpeg", name), Path.Combine(AppContext.BaseDirectory, name) }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Where(x => x.Length > 0).Select(x => Path.Combine(x.Trim('"'), name)));
        return paths.FirstOrDefault(File.Exists);
    }

    public static ProcessStartInfo StartInfo(string exe, IEnumerable<string> args, bool input = false)
    {
        var p = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = input, StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var a in args) p.ArgumentList.Add(a);
        return p;
    }

    public static async Task<(int Code, string Output, string Error)> RunAsync(string exe, IEnumerable<string> args, int timeoutMs = 15000)
    {
        using var p = new Process { StartInfo = StartInfo(exe, args) };
        p.Start(); var stdout = p.StandardOutput.ReadToEndAsync(); var stderr = p.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(timeoutMs);
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } await p.WaitForExitAsync(); throw new TimeoutException("FFmpeg 响应超时，请检查摄像头是否被其他程序占用。"); }
        return (p.ExitCode, await stdout, await stderr);
    }

    public static async Task<List<CaptureDevice>> DevicesAsync(string exe)
    {
        var r = await RunAsync(exe, ["-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy"]);
        var list = new List<CaptureDevice>();
        foreach (string line in r.Error.Split('\n'))
        {
            var device = Regex.Match(line, "\\\"(?<name>.*)\\\" \\((?<kind>video|audio)\\)");
            if (device.Success) list.Add(new(device.Groups["name"].Value, device.Groups["name"].Value, device.Groups["kind"].Value == "audio"));
            else
            {
                var alt = Regex.Match(line, "Alternative name \\\"(?<id>.*)\\\"");
                if (alt.Success && list.Count > 0) list[^1] = list[^1] with { Id = alt.Groups["id"].Value };
            }
        }
        return list;
    }

    public static async Task<List<CaptureMode>> ModesAsync(string exe, CaptureDevice camera)
    {
        var modes = new List<CaptureMode> { CaptureMode.Auto };
        if (camera == CaptureDevice.Demo) return modes;
        var r = await RunAsync(exe, ["-hide_banner", "-list_options", "true", "-f", "dshow", "-i", "video=" + camera.Id]);
        foreach (string line in r.Error.Split('\n'))
        {
            var m = Regex.Match(line, @"(?<type>pixel_format|vcodec)=(?<format>\S+).*?min s=(?<size>\d+x\d+) fps=(?<min>[\d.]+) max s=(?<maxsize>\d+x\d+) fps=(?<max>[\d.]+)");
            if (!m.Success) continue;
            string fmt = m.Groups["format"].Value;
            bool compressed = m.Groups["type"].Value == "vcodec";
            foreach (string size in new[] { m.Groups["size"].Value, m.Groups["maxsize"].Value }.Distinct())
            {
                double min = double.Parse(m.Groups["min"].Value, CultureInfo.InvariantCulture), max = double.Parse(m.Groups["max"].Value, CultureInfo.InvariantCulture);
                foreach (double fps in new[] { max, 30d, 25d, 15d }.Where(x => x >= min && x <= max).Distinct())
                { var mode = new CaptureMode(size, fps.ToString("0.###", CultureInfo.InvariantCulture), fmt, compressed); if (!modes.Contains(mode)) modes.Add(mode); }
            }
        }
        return modes;
    }

    internal static List<string> InputArgs(SessionConfig c)
    {
        var a = new List<string>();
        if (c.Camera.Id == CaptureDevice.Demo.Id)
        {
            a.AddRange(["-re", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30"]);
            if (c.TestAudio) a.AddRange(["-re", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000"]);
        }
        else
        {
            a.AddRange(["-thread_queue_size", "512", "-rtbufsize", "128M", "-f", "dshow"]);
            if (c.Mode.Size.Length > 0)
            {
                a.AddRange(["-video_size", c.Mode.Size, "-framerate", c.Mode.Fps]);
                a.AddRange([c.Mode.Compressed ? "-vcodec" : "-pixel_format", c.Mode.Format]);
            }
            a.AddRange(["-i", "video=" + c.Camera.Id]);
            if (c.Audio.Id.Length > 0) a.AddRange(["-thread_queue_size", "512", "-rtbufsize", "16M", "-f", "dshow", "-i", "audio=" + c.Audio.Id]);
        }
        return a;
    }

    public static List<string> RecordingArgs(SessionConfig c, string dir, int startNumber = 0, int runNumber = 0)
    {
        var a = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostats", "-stats_period", "0.5", "-progress", "pipe:1", "-y" };
        a.AddRange(InputArgs(c));
        string transform = VideoTransform.Filter(c.Mirror, c.Rotation);
        if (transform.Length > 0) a.AddRange(["-vf", transform]);
        a.AddRange(["-map", "0:v:0", "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-crf", c.Crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p", "-force_key_frames", "expr:gte(t,n_forced*2)", "-sc_threshold", "0"]);
        if (c.Audio.Id.Length > 0 || c.TestAudio) a.AddRange(["-map", "1:a:0", "-c:a", "aac", "-b:a", "128k", "-af", "aresample=async=1:first_pts=0"]);
        else a.Add("-an");
        if (c.TestDuration is double duration) a.AddRange(["-t", duration.ToString(CultureInfo.InvariantCulture)]);
        a.AddRange(["-max_muxing_queue_size", "1024", "-flush_packets", "1", "-f", "segment", "-segment_time", c.SegmentSeconds.ToString(CultureInfo.InvariantCulture), "-segment_start_number", startNumber.ToString(CultureInfo.InvariantCulture), "-segment_format", "mpegts", "-segment_format_options", "mpegts_flags=+resend_headers:flush_packets=1", "-reset_timestamps", "1", "-segment_list", Path.Combine(dir, runNumber == 0 ? "segments.csv" : $"segments_{runNumber:000000}.csv"), "-segment_list_type", "csv", Path.Combine(dir, "part_%06d.ts")]);
        if (c.Preview)
        {
            a.AddRange(["-map", "0:v:0", "-an", "-vf", VideoTransform.With(transform, "fps=2,scale=640:-2"), "-c:v", "mjpeg", "-q:v", "6", "-threads", "1"]);
            if (c.TestDuration is double previewDuration) a.AddRange(["-t", previewDuration.ToString(CultureInfo.InvariantCulture)]);
            a.AddRange(["-f", "tee", "[onfail=ignore:f=image2:update=1:atomic_writing=1]preview.jpg|[f=null]discard"]);
        }
        return a;
    }

    public static List<string> PreviewArgs(SessionConfig c, string file)
    {
        var a = new List<string> { "-hide_banner", "-loglevel", "warning", "-y" };
        var silent = new SessionConfig { Camera = c.Camera, Mode = c.Mode };
        a.AddRange(InputArgs(silent));
        a.AddRange(["-map", "0:v:0", "-an", "-vf", VideoTransform.With(VideoTransform.Filter(c.Mirror, c.Rotation), "fps=5,scale=960:-2"), "-c:v", "mjpeg", "-q:v", "5", "-threads", "1", "-f", "image2", "-update", "1", "-atomic_writing", "1", file]);
        return a;
    }

    public static async Task ExportAsync(string exe, string dir, string target, IProgress<string>? progress = null, CancellationToken token = default)
    {
        var state = Store.Read<SessionState>(Path.Combine(dir, "session.json"));
        if (Store.WorkerAlive(state) || Store.CaptureAlive(state)) throw new InvalidOperationException("请先停止这次录像，再导出 MP4。");
        var parts = Store.Segments(dir).Where(f => new FileInfo(f).Length > 0).ToArray();
        if (parts.Length == 0) throw new InvalidOperationException("该目录没有可导出的录像分段。");
        string list = Path.Combine(dir, "export-" + Guid.NewGuid().ToString("N") + ".txt");
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".partial.mp4";
        try
        {
            await File.WriteAllLinesAsync(list, parts.Select(f => "file '" + Path.GetFileName(f).Replace("'", "'\\''") + "'"), new UTF8Encoding(false), token);
            var args = new[] { "-hide_banner", "-loglevel", "warning", "-nostats", "-progress", "pipe:1", "-n", "-fflags", "+genpts+discardcorrupt", "-f", "concat", "-safe", "0", "-i", list, "-map", "0:v:0", "-map", "0:a:0?", "-c", "copy", "-movflags", "+faststart", temp };
            using var p = new Process { StartInfo = StartInfo(exe, args) };
            p.Start(); var errorTask = p.StandardError.ReadToEndAsync();
            using var registration = token.Register(() => { try { p.Kill(true); } catch { } });
            while (await p.StandardOutput.ReadLineAsync() is string line)
                if (line.StartsWith("out_time_us=") && long.TryParse(line[12..], out long us)) progress?.Report("正在导出 " + Store.Duration(us / 1000000d));
            await p.WaitForExitAsync(); token.ThrowIfCancellationRequested();
            string error = await errorTask;
            await File.WriteAllTextAsync(Path.Combine(dir, "export-last.log"), error);
            if (p.ExitCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 188) throw new IOException("导出未完成，原始分段已保留。\n" + error[^Math.Min(1200, error.Length)..]);
            File.Move(temp, target, false);
        }
        finally { try { File.Delete(list); } catch { } try { File.Delete(temp); } catch { } }
    }
}
