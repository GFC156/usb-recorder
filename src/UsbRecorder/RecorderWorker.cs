using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
namespace UsbRecorder;
internal static class RecorderWorker
{
    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);
    public static async Task<int> RunAsync(string directory)
    {
        string dir = Path.GetFullPath(directory);
        var config = Store.Read<SessionConfig>(Path.Combine(dir, "config.json")); if (config is null) return 2;
        using var mutex = new Mutex(true, config.IsVerification ? @"Local\UsbRecorder.Verification." + Environment.ProcessId : @"Local\UsbRecorder.Capture.v1", out bool acquired);
        var state = new SessionState { WorkerPid = Environment.ProcessId, WorkerStartedAt = new DateTimeOffset(Process.GetCurrentProcess().StartTime) };
        string stateFile = Path.Combine(dir, "session.json"), stopFile = Path.Combine(dir, "stop.request"), pauseFile = Path.Combine(dir, "pause.request"), resumeFile = Path.Combine(dir, "resume.request");
        Process? process = null; Task? logTask = null, progressTask = null;
        double completedSeconds = 0; int runNumber = 0, stateWriteErrors = 0;
        void SaveState()
        {
            var m = Store.Measure(dir); state.Bytes = m.Bytes; state.SegmentCount = m.Count; state.UpdatedAt = DateTimeOffset.Now;
            try { Store.Write(stateFile, state); }
            catch (Exception e) { if (stateWriteErrors++ < 5) try { File.AppendAllText(Path.Combine(dir, "worker-state-error.log"), $"{DateTimeOffset.Now:O} {e.Message}\n"); } catch { } }
        }
        try
        {
            if (!acquired) throw new IOException("已有另一项录像在运行，请先停止它。");
            Directory.CreateDirectory(dir);
            if (Store.Segments(dir).Length > 0) throw new IOException("此目录已经有录像，为避免覆盖，不能重复启动。");
            SaveState(); SetThreadExecutionState(0x80000001);
            while (true)
            {
                if (File.Exists(stopFile)) { state.Status = "finished"; state.Note = "录像已保存。"; break; }
                if (runNumber > 0 && Store.FreeBytes(dir) is long available && available < config.MinimumFreeBytes)
                { state.Status = "interrupted"; state.Note = "可用磁盘空间不足，无法继续录像。已有分段已保存。"; break; }
                int nextNumber = Store.Segments(dir).Select(f => int.TryParse(Path.GetFileNameWithoutExtension(f)[5..], out int n) ? n + 1 : 0).DefaultIfEmpty(0).Max();
                long mediaMicros = 0, lastProgressTicks = Stopwatch.GetTimestamp(); string speed = "", reason = ""; bool forceKilled = false;
                state.Status = "starting"; state.Note = runNumber == 0 ? "正在打开设备…" : "正在继续录像…"; state.PausedAt = null; SaveState();
                process = new Process { StartInfo = Ffmpeg.StartInfo(config.Ffmpeg, Ffmpeg.RecordingArgs(config, dir, nextNumber, runNumber), true) };
                process.StartInfo.WorkingDirectory = dir; if (!process.Start()) throw new IOException("FFmpeg 启动失败。");
                state.FfmpegPid = process.Id; state.FfmpegStartedAt = new DateTimeOffset(process.StartTime); SaveState();
                logTask = DrainLogAsync(process.StandardError, Path.Combine(dir, "ffmpeg.log"));
                var capture = process;
                progressTask = Task.Run(async () =>
                {
                    while (await capture.StandardOutput.ReadLineAsync() is string line)
                    {
                        if (line.StartsWith("out_time_us=") && long.TryParse(line[12..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
                            if (value > Interlocked.Read(ref mediaMicros)) { Interlocked.Exchange(ref mediaMicros, value); Interlocked.Exchange(ref lastProgressTicks, Stopwatch.GetTimestamp()); }
                        if (line.StartsWith("speed=")) Volatile.Write(ref speed, line[6..].Trim());
                    }
                });
                long? stoppingTicks = null;
                while (!process.HasExited)
                {
                    await Task.Delay(300); if (process.HasExited) break;
                    double runSeconds = Math.Max(0, Interlocked.Read(ref mediaMicros) / 1000000d);
                    state.MediaSeconds = completedSeconds + runSeconds; state.Speed = Volatile.Read(ref speed);
                    if (stoppingTicks is null)
                    {
                        long? free = Store.FreeBytes(dir);
                        if (File.Exists(stopFile)) reason = "stop";
                        else if (free.HasValue && free < config.MinimumFreeBytes) reason = "disk";
                        else if (Stopwatch.GetElapsedTime(Interlocked.Read(ref lastProgressTicks)).TotalSeconds > 25) reason = "stall";
                        else if (File.Exists(pauseFile)) reason = "pause";
                        if (reason.Length > 0)
                        {
                            stoppingTicks = Stopwatch.GetTimestamp(); state.Status = reason == "pause" ? "pausing" : "stopping";
                            state.Note = reason == "pause" ? "正在保存当前分段，随后暂停…" : "正在保存最后一段…";
                            try { await process.StandardInput.WriteLineAsync("q"); await process.StandardInput.FlushAsync(); } catch { }
                        }
                        else { state.Status = runSeconds > 0 ? "recording" : "starting"; state.Note = runSeconds > 0 ? "正在分段保存" : "正在打开设备…"; }
                    }
                    else if (Stopwatch.GetElapsedTime(stoppingTicks.Value).TotalSeconds > 8) { forceKilled = true; try { process.Kill(true); } catch { } }
                    SaveState();
                }
                await process.WaitForExitAsync(); await Task.WhenAll(logTask, progressTask);
                state.ExitCode = process.ExitCode;
                completedSeconds += Math.Max(0, Interlocked.Read(ref mediaMicros) / 1000000d); state.MediaSeconds = completedSeconds;
                bool clean = process.ExitCode == 0 && !forceKilled;
                process.Dispose(); process = null; logTask = progressTask = null; state.FfmpegPid = 0; state.FfmpegStartedAt = null;
                if (reason == "pause" && clean && !File.Exists(stopFile))
                {
                    File.Delete(pauseFile); state.PauseCount++; state.Status = "paused"; state.PausedAt = DateTimeOffset.Now; state.Note = "已暂停，当前分段已保存。点击「继续录像」接着录。"; SaveState();
                    while (!File.Exists(stopFile) && !File.Exists(resumeFile)) { await Task.Delay(300); SaveState(); }
                    if (File.Exists(stopFile)) { state.Status = "finished"; state.Note = "录像已保存。"; break; }
                    File.Delete(resumeFile); runNumber++; continue;
                }
                bool expected = reason == "stop" || File.Exists(stopFile) || config.TestDuration.HasValue;
                state.Status = clean && expected ? "finished" : "interrupted";
                state.Note = state.Status == "finished" ? "录像已保存。" : reason switch
                {
                    "disk" => "可用磁盘空间不足，已自动停止。请释放空间或更换保存位置。",
                    "stall" => "超过 25 秒没有新的录制进度，已停止。请检查设备、USB 连接和存储。",
                    _ => "录制意外中断。已有分段已保留，请检查最后一段和日志。"
                };
                if (forceKilled) state.Note += " FFmpeg 未正常响应，已强制结束；最后几帧可能不完整。";
                break;
            }
            if (Store.Measure(dir).Bytes == 0) { state.Status = "error"; state.Note = "未录到有效数据。请检查设备是否被占用、所选格式和声音设备。"; }
        }
        catch (Exception e)
        {
            state.Status = "error"; state.Note = e.Message;
            try { if (process is { HasExited: false }) { process.Kill(true); await process.WaitForExitAsync(); } } catch { }
            try { if (logTask is not null) await logTask; if (progressTask is not null) await progressTask; } catch { }
            try { File.AppendAllText(Path.Combine(dir, "worker-error.log"), e + "\n"); } catch { }
        }
        finally { SetThreadExecutionState(0x80000000); process?.Dispose(); state.EndedAt = DateTimeOffset.Now; state.PausedAt = null; try { SaveState(); } catch { } }
        return state.Status == "finished" ? 0 : 1;
    }
    private static async Task DrainLogAsync(StreamReader reader, string file)
    {
        StreamWriter? writer = null; long written = 0;
        try
        {
            try { writer = new StreamWriter(new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true }; } catch { }
            while (await reader.ReadLineAsync() is string line)
            {
                if (writer is null) continue;
                try
                {
                    await writer.WriteLineAsync(line); written += Encoding.UTF8.GetByteCount(line) + 2;
                    if (written > 8 * 1024 * 1024)
                    {
                        writer.Dispose(); writer = null; File.Move(file, file + ".previous", true);
                        writer = new StreamWriter(new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true }; written = 0;
                    }
                }
                catch { writer?.Dispose(); writer = null; }
            }
        }
        finally { writer?.Dispose(); }
    }
}
