using System.Diagnostics;

namespace UsbRecorder;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ThreadPool.GetMinThreads(out int minWorkers, out int minIo);
        ThreadPool.SetMinThreads(Math.Max(8, minWorkers), minIo);
        if (args.Length == 2 && args[0] == "--worker")
        {
            Environment.ExitCode = RecorderWorker.RunAsync(args[1]).GetAwaiter().GetResult();
            return;
        }
        if (args.Length == 2 && args[0] == "--self-test")
        {
            Store.UseVerificationRoot(Path.Combine(args[1], "appdata"));
            Environment.ExitCode = SelfTest.RunAsync(args[1]).GetAwaiter().GetResult();
            return;
        }
        if (args.Length == 3 && args[0] == "--engine-check")
        {
            Store.UseVerificationRoot(args[1]);
            try
            {
                string engine = Ffmpeg.Find() ?? throw new FileNotFoundException("内置引擎未找到");
                var result = Ffmpeg.RunAsync(engine, ["-version"]).GetAwaiter().GetResult();
                Store.Write(args[2], new { passed = result.Code == 0 && engine.StartsWith(Store.DataRoot), engine, version = result.Output.Split('\n')[0], notices = BundledEngine.Notices().Length });
                Environment.ExitCode = result.Code;
            }
            catch (Exception e) { Environment.ExitCode = 1; Store.Write(args[2], new { passed = false, error = e.ToString() }); }
            return;
        }
        if (args.Length == 3 && args[0] == "--export")
        {
            try
            {
                Ffmpeg.ExportAsync(Ffmpeg.Find() ?? throw new FileNotFoundException("未找到 FFmpeg。"), args[1], args[2]).GetAwaiter().GetResult();
                Store.Write(Path.Combine(args[1], "export-result.json"), new { success = true, output = args[2] });
            }
            catch (Exception e) { Environment.ExitCode = 1; Store.Write(Path.Combine(args[1], "export-result.json"), new { success = false, error = e.Message }); }
            return;
        }
        if (args.Length == 2 && args[0] == "--verification-parent")
        {
            var c = Store.Read<SessionConfig>(Path.Combine(args[1], "config.json"));
            if (c?.IsVerification != true) { Environment.ExitCode = 2; return; }
            using var child = StartSelf("--worker", args[1]);
            Store.Write(Path.Combine(args[1], "parent-child.json"), new { pid = child.Id });
            child.WaitForExit();
            return;
        }
        ApplicationConfiguration.Initialize();
        if (args.Length == 3 && args[0] == "--layout-check") { Store.UseVerificationRoot(args[1]); MainForm.VerifyLayout(args[2]); return; }
        if (args.Length == 4 && args[0] == "--playlist-check") { PlaybackForm.VerifyPlaylist(args[1], args[2], args[3]); return; }
        if (args.Length == 3 && args[0] == "--playback-check") { PlaybackForm.Verify(args[1], args[2]); return; }
        bool uiCheck = args.Length == 2 && args[0] == "--ui-check";
        if (uiCheck) Store.UseVerificationRoot(args[1]);
        using var mutex = new Mutex(true, uiCheck ? @"Local\UsbRecorder.UI.Check." + Environment.ProcessId : @"Local\UsbRecorder.UI.v1", out bool created);
        if (!created)
        {
            MessageBox.Show("录像助手已经打开，请查看任务栏。", "USB录像助手", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        Application.ThreadException += (_, e) => Report(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);
        var form = new MainForm(uiCheck); if (uiCheck) form.Text += " · 界面验证";
        Application.Run(form);
    }

    private static void Report(Exception? e)
    {
        try { Directory.CreateDirectory(Store.DataRoot); File.AppendAllText(Path.Combine(Store.DataRoot, "app-errors.log"), $"{DateTimeOffset.Now:O} {e}\n"); } catch { }
        MessageBox.Show("界面遇到错误。独立录制进程若仍在运行，会继续保存。\n请重新打开助手查看状态。\n\n" + e?.Message, "USB录像助手", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Assembly.Location is only used when Environment.ProcessPath is the dotnet host; the bundled app uses its apphost path.")]
    internal static Process StartSelf(params string[] args)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException("无法启动独立录制进程。");
    }
}
