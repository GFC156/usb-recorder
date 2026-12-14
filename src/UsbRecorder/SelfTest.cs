using System.Diagnostics;
using System.Text.Json;

namespace UsbRecorder;

internal static class SelfTest
{
    public static async Task<int> RunAsync(string root)
    {
        Directory.CreateDirectory(root);
        var report = new List<object>();
        string ffmpeg = Ffmpeg.Find() ?? throw new FileNotFoundException("ffmpeg.exe");
        string probe = Ffmpeg.Find("ffprobe.exe") ?? throw new FileNotFoundException("ffprobe.exe");
        async Task Test(string name, Func<Task<object>> test)
        {
            try { var details = await test(); report.Add(new { name, passed = true, details }); }
            catch (Exception e) { report.Add(new { name, passed = false, error = e.ToString() }); }
            Store.Write(Path.Combine(root, "report.json"), report);
        }
        SessionConfig Config(bool audio = true) => new() { Ffmpeg = ffmpeg, SegmentSeconds = 4, TestAudio = audio, Preview = true, IsVerification = true };
        async Task<(string Dir, Process Worker)> Start(string name, SessionConfig c)
        {
            string dir = Path.Combine(root, name); Directory.CreateDirectory(dir); Store.Write(Path.Combine(dir, "config.json"), c);
            var p = Program.StartSelf("--worker", dir);
            try
            {
                await WaitUntil(() =>
                {
                    var state = Store.Read<SessionState>(Path.Combine(dir, "session.json"));
                    return (state?.MediaSeconds ?? 0) > 1 || state?.IsFinal == true || p.HasExited;
                }, 35000);
            }
            catch { try { p.Kill(true); await p.WaitForExitAsync(); } catch { } p.Dispose(); throw; }
            return (dir, p);
        }
        async Task<object> CheckFiles(string dir, bool audioExpected)
        {
            var parts = Store.Segments(dir).Where(f => new FileInfo(f).Length > 0).ToArray();
            if (parts.Length == 0) throw new Exception("No recorded segments");
            var info = new List<object>();
            foreach (string part in parts)
            {
                var r = await Ffmpeg.RunAsync(probe, ["-v", "error", "-count_frames", "-show_entries", "stream=codec_type,codec_name,nb_read_frames,duration", "-of", "json", part], 20000);
                if (r.Code != 0) throw new Exception("ffprobe failed: " + r.Error);
                using var doc = JsonDocument.Parse(r.Output);
                var streams = doc.RootElement.GetProperty("streams").EnumerateArray().ToArray();
                if (!streams.Any(s => s.GetProperty("codec_type").GetString() == "video" && int.TryParse(s.GetProperty("nb_read_frames").GetString(), out int frames) && frames > 0)) throw new Exception("No decodable frames in " + part);
                if (audioExpected && !streams.Any(s => s.GetProperty("codec_type").GetString() == "audio")) throw new Exception("Missing audio");
                var decoded = await Ffmpeg.RunAsync(ffmpeg, ["-v", "error", "-i", part, "-f", "null", "-"], 20000);
                if (decoded.Code != 0) throw new Exception("Decode failed: " + decoded.Error);
                info.Add(new { file = Path.GetFileName(part), bytes = new FileInfo(part).Length, probe = JsonSerializer.Deserialize<JsonElement>(r.Output), decodeExitCode = decoded.Code, decoderMessages = decoded.Error });
            }
            return info;
        }
        await Test("normal_audio_segments_export", async () =>
        {
            var c = Config(); c.TestDuration = 11;
            var (dir, p) = await Start("normal_audio", c); using (p) { await WaitProcess(p, 25000); }
            var s = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
            if (s.Status != "finished" || s.SegmentCount < 3 || s.MediaSeconds < 10) throw new Exception("Unexpected state " + JsonSerializer.Serialize(s));
            var parts = await CheckFiles(dir, true);
            if (!File.Exists(Path.Combine(dir, "preview.jpg"))) throw new Exception("Preview missing");
            string target = Path.Combine(dir, "合并_中文 路径.mp4"); await Ffmpeg.ExportAsync(ffmpeg, dir, target);
            var r = await Ffmpeg.RunAsync(probe, ["-v", "error", "-show_entries", "format=duration", "-of", "json", target]);
            double duration = double.Parse(JsonDocument.Parse(r.Output).RootElement.GetProperty("format").GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            if (r.Code != 0 || duration < 10 || duration > 13) throw new Exception("MP4 duration wrong: " + duration);
            var decode = await Ffmpeg.RunAsync(ffmpeg, ["-v", "error", "-i", target, "-f", "null", "-"], 20000);
            if (decode.Code != 0 || decode.Error.Length > 0) throw new Exception("Merged MP4 decode: " + decode.Error);
            return new { state = s, parts, mp4Duration = duration, mp4Decode = decode.Code };
        });
        await Test("forced_ffmpeg_exit_preserves_current_segment", async () =>
        {
            var (dir, p) = await Start("kill_ffmpeg", Config());
            using (p)
            {
                await WaitUntil(() => (Store.Read<SessionState>(Path.Combine(dir, "session.json"))?.MediaSeconds ?? 0) >= 9, 18000);
                var s = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
                using var capture = Process.GetProcessById(s.FfmpegPid); capture.Kill(); await WaitProcess(p, 12000);
            }
            var result = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
            if (result.Status != "interrupted" || result.SegmentCount < 3) throw new Exception("Interruption not handled");
            var parts = await CheckFiles(dir, true);
            string target = Path.Combine(dir, "异常恢复.mp4"); await Ffmpeg.ExportAsync(ffmpeg, dir, target);
            var decode = await Ffmpeg.RunAsync(ffmpeg, ["-v", "error", "-i", target, "-f", "null", "-"], 20000);
            if (decode.Code != 0) throw new Exception("Interrupted export failed to decode");
            return new { state = result, parts, exportBytes = new FileInfo(target).Length, decode = decode.Code };
        });
        await Test("manual_stop_without_audio", async () =>
        {
            var (dir, p) = await Start("manual_silent", Config(false));
            using (p) { await Task.Delay(3500); File.WriteAllText(Path.Combine(dir, "stop.request"), "stop"); await WaitProcess(p, 13000); }
            var s = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
            if (s.Status != "finished" || s.MediaSeconds < 3) throw new Exception("Stop failed");
            return new { state = s, parts = await CheckFiles(dir, false) };
        });
        await Test("low_disk_stops_without_deleting_files", async () =>
        {
            var c = Config(false); c.MinimumFreeBytes = long.MaxValue;
            var (dir, p) = await Start("low_disk", c); using (p) { await WaitProcess(p, 12000); }
            var s = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
            if (s.Status != "interrupted" || !s.Note.Contains("空间不足")) throw new Exception("Disk guard did not trigger: " + JsonSerializer.Serialize(s));
            return new { state = s, parts = await CheckFiles(dir, false) };
        });
        await Test("missing_device_reports_failure", async () =>
        {
            var c = Config(false); c.Camera = new("不存在的测试摄像头", "UsbRecorder_missing_test_device");
            var (dir, p) = await Start("missing_device", c); using (p) { await WaitProcess(p, 12000); }
            var s = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
            if (s.Status != "error" || s.Bytes != 0) throw new Exception("Missing device incorrectly marked saved");
            return new { state = s };
        });
        await Test("export_refuses_active_recording", async () =>
        {
            var (dir, p) = await Start("active_export", Config(false));
            using (p)
            {
                try
                {
                    bool refused = false; try { await Ffmpeg.ExportAsync(ffmpeg, dir, Path.Combine(dir, "should-not-exist.mp4")); } catch (InvalidOperationException) { refused = true; }
                    if (!refused) throw new Exception("Active recording was exported");
                    return new { refused };
                }
                finally { File.WriteAllText(Path.Combine(dir, "stop.request"), "stop"); await WaitProcess(p, 12000); }
            }
        });
        await Test("preview_write_failure_does_not_stop_recording", async () =>
        {
            var c = Config(false); c.TestDuration = 6;
            string dir = Path.Combine(root, "broken_preview"); Directory.CreateDirectory(Path.Combine(dir, "preview.jpg"));
            var (_, p) = await Start("broken_preview", c); using (p) { await WaitProcess(p, 18000); }
            var s = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
            if (s.Status != "finished" || s.MediaSeconds < 5) throw new Exception("Optional preview failure stopped recording: " + JsonSerializer.Serialize(s));
            return new { state = s, parts = await CheckFiles(dir, false) };
        });
        await Test("status_file_lock_does_not_stop_recording", async () =>
        {
            var c = Config(false); c.TestDuration = 9;
            var (dir, p) = await Start("locked_status", c);
            using (p)
            {
                using (var held = new FileStream(Path.Combine(dir, "session.json"), FileMode.Open, FileAccess.Read, FileShare.Read)) { await Task.Delay(2100); }
                await WaitProcess(p, 20000);
            }
            var s = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
            if (s.Status != "finished" || s.MediaSeconds < 8) throw new Exception("Metadata lock stopped capture");
            return new { state = s, parts = await CheckFiles(dir, false) };
        });
        await Test("parent_crash_does_not_stop_worker", async () =>
        {
            string dir = Path.Combine(root, "parent_crash"); Directory.CreateDirectory(dir); Store.Write(Path.Combine(dir, "config.json"), Config(false));
            using var parent = Program.StartSelf("--verification-parent", dir);
            try
            {
                await WaitUntil(() => (Store.Read<SessionState>(Path.Combine(dir, "session.json"))?.MediaSeconds ?? 0) > 1, 35000);
                var before = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
                parent.Kill(); await parent.WaitForExitAsync();
                await WaitUntil(() => (Store.Read<SessionState>(Path.Combine(dir, "session.json"))?.MediaSeconds ?? 0) >= before.MediaSeconds + 4, 13000);
                var after = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
                if (!Store.WorkerAlive(after)) throw new Exception("Worker died with parent");
                return new { workerPid = after.WorkerPid, secondsBeforeCrash = before.MediaSeconds, secondsAfterCrash = after.MediaSeconds };
            }
            finally
            {
                File.WriteAllText(Path.Combine(dir, "stop.request"), "stop");
                await WaitUntil(() => Store.Read<SessionState>(Path.Combine(dir, "session.json"))?.IsFinal == true, 15000);
                if (!parent.HasExited) { try { parent.Kill(); } catch { } }
                await CheckFiles(dir, false);
            }
        });
        await Test("pause_resume_twice_preserves_files_and_media_timeline", async () =>
        {
            var (dir, worker) = await Start("pause_resume", Config());
            using (worker)
            {
                try
                {
                    for (int cycle = 0; cycle < 2; cycle++)
                    {
                        double before = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!.MediaSeconds;
                        await WaitUntil(() => (Store.Read<SessionState>(Path.Combine(dir, "session.json"))?.MediaSeconds ?? 0) > before + 2, 20000);
                        File.WriteAllText(Path.Combine(dir, "pause.request"), "pause");
                        await WaitUntil(() => Store.Read<SessionState>(Path.Combine(dir, "session.json"))?.Status == "paused", 15000);
                        var paused = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
                        var hashes = Store.Segments(dir).ToDictionary(f => f, f => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))));
                        long bytes = Store.Measure(dir).Bytes; double seconds = paused.MediaSeconds;
                        await Task.Delay(1300);
                        var still = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
                        if (Store.Measure(dir).Bytes != bytes || still.MediaSeconds != seconds || Store.CaptureAlive(still)) throw new Exception("Paused capture still advances or holds camera");
                        bool deleteBlocked = false;
                        try { RecordingFiles.ValidateDelete(dir, root, false); } catch (InvalidOperationException) { deleteBlocked = true; }
                        if (!deleteBlocked) throw new Exception("Paused recording can be deleted");
                        File.WriteAllText(Path.Combine(dir, "resume.request"), "resume");
                        await WaitUntil(() => (Store.Read<SessionState>(Path.Combine(dir, "session.json"))?.MediaSeconds ?? 0) > seconds + 1, 20000);
                        foreach (var entry in hashes) if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(entry.Key))) != entry.Value) throw new Exception("A saved segment was overwritten after resume");
                    }
                }
                finally { File.WriteAllText(Path.Combine(dir, "stop.request"), "stop"); await WaitProcess(worker, 18000); }
            }
            var final = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
            if (final.Status != "finished" || final.PauseCount != 2) throw new Exception("Pause/resume session did not finish");
            var parts = await CheckFiles(dir, true); string target = Path.Combine(dir, "暂停继续合并.mp4"); await Ffmpeg.ExportAsync(ffmpeg, dir, target);
            var decoded = await Ffmpeg.RunAsync(ffmpeg, ["-v", "error", "-i", target, "-f", "null", "-"], 20000);
            if (decoded.Code != 0 || decoded.Error.Length > 0) throw new Exception("Resumed MP4 decode error: " + decoded.Error);
            var probeResult = await Ffmpeg.RunAsync(probe, ["-v", "error", "-show_entries", "format=duration", "-of", "json", target]);
            double duration = double.Parse(JsonDocument.Parse(probeResult.Output).RootElement.GetProperty("format").GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            if (Math.Abs(duration - final.MediaSeconds) > 1.5) throw new Exception("Pause gap was included in media timeline");
            return new { state = final, parts, mp4Duration = duration };
        });
        await Test("stop_while_paused_finishes_without_reopening_camera", async () =>
        {
            var (dir, worker) = await Start("stop_paused", Config(false)); using (worker)
            {
                try
                {
                    File.WriteAllText(Path.Combine(dir, "pause.request"), "pause");
                    await WaitUntil(() => Store.Read<SessionState>(Path.Combine(dir, "session.json"))?.Status == "paused", 15000);
                }
                finally { File.WriteAllText(Path.Combine(dir, "stop.request"), "stop"); await WaitProcess(worker, 15000); }
            }
            var state = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
            if (state.Status != "finished" || state.PauseCount != 1) throw new Exception("Stopping while paused failed");
            return new { state, parts = await CheckFiles(dir, false) };
        });
        await Test("hd_and_audio_defaults", () =>
        {
            var vga = new CaptureMode("640x480", "30", "yuyv422", false);
            var slowHd = new CaptureMode("1920x1080", "5", "yuyv422", false);
            var hd = new CaptureMode("1280x720", "30", "mjpeg", true);
            var fullHd = new CaptureMode("1920x1080", "30", "mjpeg", true);
            if (CaptureDefaults.PreferredMode([CaptureMode.Auto, vga, slowHd, hd]) != hd) throw new Exception("Chose slow HD or low resolution");
            if (CaptureDefaults.PreferredMode([vga, slowHd, hd, fullHd]) != fullHd) throw new Exception("Did not choose available 1080p30");
            var camera = new CaptureDevice("C920", "camera"); var microphone = new CaptureDevice("麦克风 (C920)", "mic", true);
            if (CaptureDefaults.PreferredAudio(camera, [new("系统麦克风", "other", true), microphone]) != microphone) throw new Exception("Camera microphone was not preferred");
            if (CaptureDefaults.PreferredAudio(camera, []) != CaptureDevice.Silent) throw new Exception("Missing microphone fallback failed");
            return Task.FromResult<object>(new { fullHd = fullHd.ToString(), microphone = microphone.Name });
        });
        await Test("delete_guards_and_recycle_generated_fixture", () =>
        {
            string fixture = Path.Combine(root, "delete_fixture"); Directory.CreateDirectory(fixture); File.WriteAllBytes(Path.Combine(fixture, "part_000000.ts"), new byte[188]);
            Store.Write(Path.Combine(fixture, "session.json"), new SessionState { WorkerPid = Environment.ProcessId, WorkerStartedAt = new DateTimeOffset(Process.GetCurrentProcess().StartTime) });
            bool activeBlocked = false, busyBlocked = false, rootBlocked = false;
            try { RecordingFiles.ValidateDelete(fixture, root, false); } catch (InvalidOperationException) { activeBlocked = true; }
            Store.Write(Path.Combine(fixture, "session.json"), new SessionState { Status = "finished" });
            try { RecordingFiles.ValidateDelete(fixture, root, true); } catch (InvalidOperationException) { busyBlocked = true; }
            try { RecordingFiles.ValidateDelete(root, root, false); } catch (InvalidOperationException) { rootBlocked = true; }
            if (!activeBlocked || !busyBlocked || !rootBlocked) throw new Exception("Deletion guard failed");
            RecordingFiles.Recycle(fixture, root, false);
            if (Directory.Exists(fixture)) throw new Exception("Generated fixture was not moved to Recycle Bin");
            return Task.FromResult<object>(new { activeBlocked, busyBlocked, rootBlocked, recycled = true });
        });
        await Test("in_app_playback_pause_seek_resume", async () =>
        {
            string output = Path.Combine(root, "playback-check.json");
            using var player = Program.StartSelf("--playback-check", Path.Combine(root, "normal_audio", "合并_中文 路径.mp4"), output);
            await WaitProcess(player, 35000);
            var result = Store.Read<JsonElement>(output);
            if (player.ExitCode != 0 || result.ValueKind != JsonValueKind.Object || !result.GetProperty("passed").GetBoolean()) throw new Exception("Playback verification failed: " + Store.Tail(output));
            return result;
        });
        await Test("automatic_library_discovery_without_history", () =>
        {
            string scanRoot = Path.Combine(root, "library_fixture");
            string first = Path.Combine(scanRoot, "录像_一"); string second = Path.Combine(scanRoot, "子目录", "录像_二");
            Directory.CreateDirectory(first); Directory.CreateDirectory(second); Directory.CreateDirectory(Path.Combine(scanRoot, "空目录"));
            string unrelated = Path.Combine(scanRoot, "普通软件"); Directory.CreateDirectory(unrelated); File.WriteAllText(Path.Combine(unrelated, "config.json"), "{}");
            File.WriteAllBytes(Path.Combine(first, "part_000000.ts"), new byte[188]); File.WriteAllBytes(Path.Combine(second, "part_000000.ts"), new byte[188]);
            var result = RecordingLibrary.Discover([scanRoot, scanRoot], []);
            if (result.Directories.Length != 2 || !result.Directories.Contains(first) || !result.Directories.Contains(second)) throw new Exception("自动发现或去重失败");
            return Task.FromResult<object>(new { count = result.Directories.Length, noHistoryRequired = true, nested = true });
        });
        await Test("mirror_and_all_rotations_match_corner_pixels", async () =>
        {
            string fixture = Path.Combine(root, "transform_fixture"); Directory.CreateDirectory(fixture); int cases = 0;
            string input = "color=c=black:s=160x96:r=1,drawbox=x=0:y=0:w=80:h=48:c=red:t=fill,drawbox=x=80:y=0:w=80:h=48:c=lime:t=fill,drawbox=x=0:y=48:w=80:h=48:c=blue:t=fill,drawbox=x=80:y=48:w=80:h=48:c=white:t=fill";
            int[][] colors = [[255,0,0], [0,255,0], [0,0,255], [255,255,255]];
            foreach (int rotation in new[] { 0, 90, 180, 270 })
                foreach (bool mirror in new[] { false, true })
                {
                    string filter = VideoTransform.Filter(mirror, rotation);
                    string target = Path.Combine(fixture, $"{rotation}_{mirror}.rgb");
                    var result = await Ffmpeg.RunAsync(ffmpeg, ["-v", "error", "-f", "lavfi", "-i", input, "-vf", filter.Length == 0 ? "null" : filter, "-frames:v", "1", "-pix_fmt", "rgb24", "-f", "rawvideo", "-y", target]);
                    if (result.Code != 0) throw new Exception(result.Error);
                    int width = rotation is 90 or 270 ? 96 : 160, height = rotation is 90 or 270 ? 160 : 96;
                    int[] expected = rotation switch { 90 => [2,0,3,1], 180 => [3,2,1,0], 270 => [1,3,0,2], _ => [0,1,2,3] };
                    if (mirror) { (expected[0],expected[1])=(expected[1],expected[0]); (expected[2],expected[3])=(expected[3],expected[2]); }
                    byte[] pixels = File.ReadAllBytes(target);
                    if (pixels.Length != width * height * 3) throw new Exception("旋转后宽高错误");
                    for (int corner = 0; corner < 4; corner++)
                    {
                        int x = corner % 2 == 0 ? width / 4 : width * 3 / 4, y = corner < 2 ? height / 4 : height * 3 / 4;
                        int offset = (y * width + x) * 3;
                        for (int channel = 0; channel < 3; channel++) if (Math.Abs(pixels[offset + channel] - colors[expected[corner]][channel]) > 16) throw new Exception($"旋转 {rotation} 镜像 {mirror} 像素方向错误");
                    }
                    var config = Config(false); config.Mirror = mirror; config.Rotation = rotation;
                    var recordArgs = Ffmpeg.RecordingArgs(config, fixture);
                    if (filter.Length > 0 && !recordArgs.Contains(filter)) throw new Exception("录像未应用画面变换");
                    if (!recordArgs.Contains(VideoTransform.With(filter, "fps=2,scale=640:-2")) || !Ffmpeg.PreviewArgs(config, "test.jpg").Contains(VideoTransform.With(filter, "fps=5,scale=960:-2"))) throw new Exception("预览和录像方向不一致");
                    cases++;
                }
            return new { cases, cornersChecked = cases * 4 };
        });
        await Test("rotated_recording_preview_export_decode", async () =>
        {
            var c = Config(); c.Rotation = 90; c.Mirror = true; c.TestDuration = 3;
            var (dir, worker) = await Start("rotated_capture", c); using (worker) { await WaitProcess(worker, 25000); }
            var state = Store.Read<SessionState>(Path.Combine(dir, "session.json"))!;
            if (state.Status != "finished") throw new Exception("旋转录像失败");
            string target = Path.Combine(dir, "rotated.mp4"); await Ffmpeg.ExportAsync(ffmpeg, dir, target);
            var result = await Ffmpeg.RunAsync(probe, ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "json", target]);
            using var document = JsonDocument.Parse(result.Output); var video = document.RootElement.GetProperty("streams")[0];
            if (video.GetProperty("width").GetInt32() != 720 || video.GetProperty("height").GetInt32() != 1280) throw new Exception("录像没有实际旋转像素");
            using var preview = Image.FromFile(Path.Combine(dir, "preview.jpg"));
            if (preview.Width >= preview.Height) throw new Exception("录制预览没有同步旋转");
            var decode = await Ffmpeg.RunAsync(ffmpeg, ["-v", "error", "-i", target, "-f", "null", "-"], 20000);
            if (decode.Code != 0 || decode.Error.Length > 0) throw new Exception("旋转录像解码失败");
            return new { width = 720, height = 1280, previewWidth = preview.Width, previewHeight = preview.Height, decode = decode.Code };
        });
        await Test("single_player_playlist_switches_both_directions", async () =>
        {
            string second = Path.Combine(root, "manual_silent", "second.mp4"); await Ffmpeg.ExportAsync(ffmpeg, Path.Combine(root, "manual_silent"), second);
            string output = Path.Combine(root, "playlist-check.json");
            using var process = Program.StartSelf("--playlist-check", Path.Combine(root, "normal_audio", "合并_中文 路径.mp4"), second, output);
            await WaitProcess(process, 40000); var result = Store.Read<JsonElement>(output);
            if (process.ExitCode != 0 || result.ValueKind != JsonValueKind.Object || !result.GetProperty("passed").GetBoolean()) throw new Exception(Store.Tail(output));
            return result;
        });
        await Test("desktop_and_minimum_window_keep_16_9_preview", async () =>
        {
            string data = Path.Combine(root, "layout-appdata"); Directory.CreateDirectory(data);
            Store.Write(Path.Combine(data, "settings.json"), new UserSettings { OutputRoot = root, CameraId = CaptureDevice.Demo.Id, PreferencesVersion = 2 });
            string output = Path.Combine(root, "layout-check.json");
            using var process = Program.StartSelf("--layout-check", data, output); await WaitProcess(process, 40000);
            var result = Store.Read<JsonElement>(output);
            if (process.ExitCode != 0 || result.ValueKind != JsonValueKind.Object || !result.GetProperty("passed").GetBoolean()) throw new Exception(Store.Tail(output));
            return result;
        });
        bool passed = report.All(x => JsonSerializer.SerializeToElement(x).GetProperty("passed").GetBoolean());
        Store.Write(Path.Combine(root, "summary.json"), new { passed, tests = report.Count, completedAt = DateTimeOffset.Now });
        return passed ? 0 : 1;
    }

    private static async Task WaitUntil(Func<bool> predicate, int ms)
    {
        var timer = Stopwatch.StartNew(); while (!predicate()) { if (timer.ElapsedMilliseconds > ms) throw new TimeoutException("Condition not reached"); await Task.Delay(150); }
    }
    private static async Task WaitProcess(Process process, int timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try { await process.WaitForExitAsync(cts.Token); } catch { try { process.Kill(true); } catch { } throw; }
    }
}
