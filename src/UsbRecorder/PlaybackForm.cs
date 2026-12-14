using System.ComponentModel;
namespace UsbRecorder;

internal sealed record PlaybackSource(string File, string? CacheDirectory = null);

internal sealed class PlaybackForm : Form
{
    private readonly WmpHost player = new() { Dock = DockStyle.Fill };
    private readonly Button toggle = new() { Text = "播放", AutoSize = true }, rewind = new() { Text = "从头播放", AutoSize = true };
    private readonly TrackBar seek = new() { Dock = DockStyle.Fill, Maximum = 1000, TickStyle = TickStyle.None, AccessibleName = "播放进度" };
    private readonly TrackBar volume = new() { Width = 100, Maximum = 100, Value = 70, TickStyle = TickStyle.None, AccessibleName = "音量" };
    private readonly Label time = new() { Text = "请选择录像", AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
    private readonly Label info = new() { Dock = DockStyle.Bottom, Height = 60, Text = "选择右侧录像，可在此窗口直接切换。", Padding = new Padding(8), AutoEllipsis = true };
    private readonly ListBox recordings = new() { Dock = DockStyle.Fill, IntegralHeight = false, BorderStyle = BorderStyle.None, AccessibleName = "已识别录像列表", DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 48 };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 250 };
    private readonly Func<string, CancellationToken, Task<PlaybackSource>>? resolve;
    private readonly SemaphoreSlim switchGate = new(1, 1);
    private CancellationTokenSource? switchCancellation;
    private PlaybackSource? source;
    private string? currentDirectory, requestedDirectory, initialFile;
    private int generation;
    private bool dragging, ready, updatingList, closing;
    public event EventHandler? StateChanged;
    internal double Position => ready ? Convert.ToDouble(player.Ocx.controls.currentPosition) : 0;
    internal double Duration => ready && player.Ocx.currentMedia is not null ? Convert.ToDouble(player.Ocx.currentMedia.duration) : 0;
    internal int PlayState => ready ? Convert.ToInt32(player.Ocx.playState) : 0;
    internal string? LastError { get; private set; }
    internal bool IsPreparing => requestedDirectory is not null;
    internal bool Uses(string directory) => directory.Equals(currentDirectory, StringComparison.OrdinalIgnoreCase) || directory.Equals(requestedDirectory, StringComparison.OrdinalIgnoreCase);

    public PlaybackForm(string path, string title) : this([], null)
    {
        initialFile = Path.GetFullPath(path);
        Text = "USB录像助手 · 播放录像 · " + title;
    }
    public PlaybackForm(IEnumerable<PlaybackItem> items, Func<string, CancellationToken, Task<PlaybackSource>>? resolver)
    {
        resolve = resolver; Text = "USB录像助手 · 播放录像"; ClientSize = new Size(1150, 720); MinimumSize = new Size(880, 540);
        StartPosition = FormStartPosition.CenterParent; Font = new Font("Microsoft YaHei UI", 9); AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Color.FromArgb(20, 26, 36);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Margin = Padding.Empty };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100)); layout.ColumnStyles.Add(new(SizeType.Absolute, 265));
        layout.RowStyles.Add(new(SizeType.Percent, 100)); layout.RowStyles.Add(new(SizeType.Absolute, 34)); layout.RowStyles.Add(new(SizeType.Absolute, 48));
        ((ISupportInitialize)player).BeginInit(); layout.Controls.Add(player, 0, 0); ((ISupportInitialize)player).EndInit();
        var sidebar = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Padding = new Padding(12, 12, 8, 4), Margin = Padding.Empty };
        var heading = new Label { Text = "已识别的录像", Dock = DockStyle.Top, Height = 36, Font = new Font(Font, FontStyle.Bold), ForeColor = Color.FromArgb(27, 36, 49) };
        info.BackColor = Color.FromArgb(244, 246, 249); info.ForeColor = Color.FromArgb(77, 89, 108);
        sidebar.Controls.Add(recordings); sidebar.Controls.Add(info); sidebar.Controls.Add(heading); layout.Controls.Add(sidebar, 1, 0);
        seek.BackColor = Color.FromArgb(244, 246, 249); layout.Controls.Add(seek, 0, 1); layout.SetColumnSpan(seek, 2);
        var controls = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(244, 246, 249), Padding = new Padding(12, 6, 12, 0), WrapContents = false };
        var previous = new Button { Text = "上一条", AutoSize = true }; var next = new Button { Text = "下一条", AutoSize = true };
        controls.Controls.AddRange([toggle, rewind, previous, next, time, new Label { Text = "音量", AutoSize = true, Padding = new Padding(12, 6, 0, 0) }, volume]);
        layout.Controls.Add(controls, 0, 2); layout.SetColumnSpan(controls, 2); Controls.Add(layout);
        recordings.DrawItem += (_, e) =>
        {
            e.DrawBackground();
            if (e.Index >= 0 && e.Index < recordings.Items.Count)
            {
                var item = (PlaybackItem)recordings.Items[e.Index];
                Color color = (e.State & DrawItemState.Selected) != 0 ? SystemColors.HighlightText : Color.FromArgb(27, 36, 49);
                TextRenderer.DrawText(e.Graphics, item.Title.Replace("  ·  ", "\n"), Font, Rectangle.Inflate(e.Bounds, -6, -3), color, TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
            }
            e.DrawFocusRectangle();
        };
        recordings.SelectedIndexChanged += async (_, _) => { if (!updatingList && recordings.SelectedItem is PlaybackItem item) await SelectDirectoryAsync(item.Directory); };
        previous.Click += (_, _) => { if (recordings.Items.Count > 0) recordings.SelectedIndex = Math.Max(0, recordings.SelectedIndex - 1); };
        next.Click += (_, _) => { if (recordings.Items.Count > 0) recordings.SelectedIndex = Math.Min(recordings.Items.Count - 1, recordings.SelectedIndex + 1); };
        Shown += (_, _) =>
        {
            try
            {
                player.Ocx.uiMode = "none"; player.Ocx.stretchToFit = false; player.Ocx.enableContextMenu = false;
                player.Ocx.settings.autoStart = true; player.Ocx.settings.enableErrorDialogs = false; player.Ocx.settings.volume = volume.Value;
                ready = true; timer.Start();
                if (initialFile is not null) OpenFile(initialFile);
            }
            catch (Exception e) { LastError = e.Message; info.Text = "播放器未就绪：" + e.Message; toggle.Enabled = rewind.Enabled = seek.Enabled = false; }
        };
        toggle.Click += (_, _) => { try { if (PlayState == 3) Pause(); else Play(); } catch (Exception e) { LastError = e.Message; } };
        rewind.Click += (_, _) => { try { Seek(0); Play(); } catch (Exception e) { LastError = e.Message; } };
        seek.MouseDown += (_, _) => dragging = true;
        seek.MouseUp += (_, _) => { dragging = false; ApplySeek(); };
        seek.KeyUp += (_, e) => { if (e.KeyCode is Keys.Left or Keys.Right or Keys.PageDown or Keys.PageUp or Keys.Home or Keys.End) ApplySeek(); };
        volume.ValueChanged += (_, _) => { if (ready) try { player.Ocx.settings.volume = volume.Value; } catch { } };
        timer.Tick += (_, _) =>
        {
            try
            {
                double duration = Duration, position = Position;
                time.Text = $"{Store.Duration(position)} / {Store.Duration(duration)}"; toggle.Text = PlayState == 3 ? "暂停" : "播放";
                if (!dragging && duration > 0) seek.Value = Math.Clamp((int)(position / duration * 1000), 0, 1000);
                if (Convert.ToInt32(player.Ocx.error.errorCount) > 0)
                { LastError = Convert.ToString(player.Ocx.error.item(0).errorDescription); info.Text = "无法播放：" + LastError; }
            }
            catch (Exception e) { LastError = e.Message; }
        };
        FormClosing += (_, _) => { closing = true; generation++; switchCancellation?.Cancel(); };
        FormClosed += (_, _) =>
        {
            timer.Stop(); ReleaseFile(); ready = false; _ = CleanupAsync(source); source = null; currentDirectory = requestedDirectory = null;
        };
        SetPlaylist(items);
    }

    public void SetPlaylist(IEnumerable<PlaybackItem> items)
    {
        if (closing || IsDisposed) return;
        var incoming = items.ToArray();
        if (recordings.Items.Cast<PlaybackItem>().SequenceEqual(incoming)) return;
        string? selected = requestedDirectory ?? currentDirectory;
        updatingList = true; recordings.BeginUpdate();
        try
        {
            recordings.Items.Clear(); recordings.Items.AddRange(incoming.Cast<object>().ToArray());
            recordings.SelectedIndex = Array.FindIndex(incoming, x => x.Directory.Equals(selected, StringComparison.OrdinalIgnoreCase));
        }
        finally { recordings.EndUpdate(); updatingList = false; }
    }

    public async Task SelectDirectoryAsync(string directory)
    {
        if (closing || resolve is null) return;
        if (currentDirectory?.Equals(directory, StringComparison.OrdinalIgnoreCase) == true && !IsPreparing) { Activate(); return; }
        int mine = ++generation; switchCancellation?.Cancel();
        var cancellation = new CancellationTokenSource(); switchCancellation = cancellation; var token = cancellation.Token;
        requestedDirectory = directory; info.Text = "正在准备所选录像…"; StateChanged?.Invoke(this, EventArgs.Empty);
        updatingList = true;
        recordings.SelectedIndex = recordings.Items.Cast<PlaybackItem>().ToList().FindIndex(x => x.Directory.Equals(directory, StringComparison.OrdinalIgnoreCase));
        updatingList = false;
        PlaybackSource? prepared = null; bool entered = false;
        try
        {
            await switchGate.WaitAsync(token); entered = true;
            prepared = await resolve(directory, token); token.ThrowIfCancellationRequested();
            if (closing || mine != generation) return;
            ReleaseFile(); await CleanupAsync(source); token.ThrowIfCancellationRequested();
            if (closing || mine != generation) return;
            source = prepared; prepared = null;
            OpenFile(source.File); currentDirectory = directory; LastError = null;
            Text = "USB录像助手 · 播放录像 · " + Path.GetFileName(directory);
            info.Text = Path.GetFileName(directory);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (mine == generation && !closing) { LastError = e.Message; info.Text = "无法播放：" + e.Message; }
        }
        finally
        {
            if (prepared is not null) await CleanupAsync(prepared);
            if (entered) switchGate.Release();
            cancellation.Dispose();
            if (mine == generation) { switchCancellation = null; requestedDirectory = null; if (!closing) StateChanged?.Invoke(this, EventArgs.Empty); }
        }
    }

    private void OpenFile(string path)
    {
        if (!ready) throw new InvalidOperationException("内置播放器未就绪，需要系统 Windows Media Player 媒体组件。");
        player.Ocx.error.clearErrorQueue(); player.Ocx.URL = Path.GetFullPath(path); player.Ocx.controls.play(); seek.Value = 0;
    }
    private void ReleaseFile()
    {
        if (ready) try { player.Ocx.controls.stop(); player.Ocx.URL = ""; } catch { }
    }
    private static async Task CleanupAsync(PlaybackSource? item)
    {
        if (item?.CacheDirectory is null) return;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try { File.Delete(item.File); Directory.Delete(item.CacheDirectory); return; }
            catch { await Task.Delay(150); }
        }
    }
    internal void Play() { if (ready) player.Ocx.controls.play(); }
    internal void Pause() { if (ready) player.Ocx.controls.pause(); }
    internal void Seek(double seconds) { if (ready) player.Ocx.controls.currentPosition = Math.Clamp(seconds, 0, Math.Max(0, Duration)); }
    private void ApplySeek() { try { Seek(Duration * seek.Value / 1000d); } catch (Exception e) { LastError = e.Message; } }
    protected override void Dispose(bool disposing) { if (disposing) timer.Dispose(); base.Dispose(disposing); }

    internal static void VerifyPlaylist(string first, string second, string report)
    {
        try
        {
            using var form = new PlaybackForm([new("first", "第一条"), new("second", "第二条")],
                (key, token) => Task.FromResult(new PlaybackSource(key == "first" ? first : second)));
            using var clock = new System.Windows.Forms.Timer { Interval = 250 };
            int stage = 0; IntPtr original = IntPtr.Zero; var elapsed = System.Diagnostics.Stopwatch.StartNew();
            clock.Tick += async (_, _) =>
            {
                if (stage == 99) return;
                try
                {
                    if (elapsed.Elapsed.TotalSeconds > 30 || form.LastError is not null) throw new Exception(form.LastError ?? "列表播放超时");
                    if (stage == 0 && form.ready)
                    {
                        stage = 1; original = form.Handle; await form.SelectDirectoryAsync("first");
                    }
                    else if (stage == 1 && form.Position > .4)
                    {
                        stage = 2; await form.SelectDirectoryAsync("second");
                    }
                    else if (stage == 2 && form.currentDirectory == "second" && form.Position > .4)
                    {
                        if (form.Handle != original || form.recordings.Items.Count != 2 || form.recordings.SelectedIndex != 1) throw new Exception("没有在同一窗口切换到第二条");
                        stage = 3; await form.SelectDirectoryAsync("first");
                    }
                    else if (stage == 3 && form.currentDirectory == "first" && form.Position > .4)
                    {
                        bool sameWindow = form.Handle == original;
                        if (!sameWindow) throw new Exception("播放器窗口被重新创建");
                        Store.Write(report, new { passed = true, sameWindow, items = form.recordings.Items.Count, switches = 2, position = form.Position });
                        stage = 99; clock.Stop(); form.Close();
                    }
                }
                catch (Exception e) { Store.Write(report, new { passed = false, error = e.ToString() }); Environment.ExitCode = 1; stage = 99; clock.Stop(); form.Close(); }
            };
            form.Shown += (_, _) => clock.Start(); Application.Run(form);
        }
        catch (Exception e) { Environment.ExitCode = 1; Store.Write(report, new { passed = false, error = e.ToString() }); }
    }

    internal static void Verify(string path, string report)
    {
        try
        {
            using var form = new PlaybackForm(path, "USB录像助手 · 播放验证"); using var clock = new System.Windows.Forms.Timer { Interval = 300 };
            var elapsed = System.Diagnostics.Stopwatch.StartNew(); int stage = 0; double paused = 0, resumed = 0;
            void Fail(string message) { Store.Write(report, new { passed = false, error = message, position = form.Position, duration = form.Duration }); Environment.ExitCode = 1; clock.Stop(); form.Close(); }
            clock.Tick += (_, _) =>
            {
                try
                {
                    if (form.LastError is not null) { Fail(form.LastError); return; }
                    if (elapsed.Elapsed.TotalSeconds > 25) { Fail("播放未在时限内就绪"); return; }
                    if (stage == 0 && form.Duration > 2 && form.Position > .3) { form.Pause(); paused = form.Position; stage = 1; elapsed.Restart(); }
                    else if (stage == 1 && elapsed.Elapsed.TotalSeconds > .8)
                    {
                        if (Math.Abs(form.Position - paused) > .35) { Fail("暂停后进度仍在前进"); return; }
                        form.Seek(form.Duration * .45); resumed = form.Position; form.Play(); stage = 2; elapsed.Restart();
                    }
                    else if (stage == 2 && form.Position > resumed + .4)
                    { Store.Write(report, new { passed = true, duration = form.Duration, pausedAt = paused, soughtTo = resumed, resumedAt = form.Position, playState = form.PlayState }); clock.Stop(); form.Close(); }
                }
                catch (Exception e) { Fail(e.ToString()); }
            };
            form.Shown += (_, _) => clock.Start(); Application.Run(form);
        }
        catch (Exception e) { Environment.ExitCode = 1; Store.Write(report, new { passed = false, error = e.ToString() }); }
    }
}
internal sealed class WmpHost : AxHost
{
    internal WmpHost() : base("6BF52A52-394A-11d3-B153-00C04F79FAA6") { }
    internal dynamic Ocx => GetOcx()!;
}
