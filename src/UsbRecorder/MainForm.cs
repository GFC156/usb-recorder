using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text;

namespace UsbRecorder;

internal sealed class MainForm : Form
{
    private static readonly Color Ink = Color.FromArgb(27, 36, 49), Muted = Color.FromArgb(99, 111, 128), Blue = Color.FromArgb(32, 86, 176), Red = Color.FromArgb(185, 39, 54);
    private readonly UserSettings settings = Store.LoadSettings();
    private readonly bool verification;
    private readonly ComboBox camera = Combo("摄像头"), audio = Combo("录音设备"), mode = Combo("画面格式"), rotation = Combo("旋转"), quality = Combo("画质"), segment = Combo("保存分段");
    private readonly CheckBox mirror = new() { Text = "水平镜像", AutoSize = true, ForeColor = Ink, Cursor = Cursors.Hand, Margin = new Padding(0, 7, 8, 10) };
    private readonly TextBox output = new() { ReadOnly = true, Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle };
    private readonly Button refresh = Button("刷新设备"), reload = Button("重新加载"), previewButton = Button("预览画面"), record = Button("开始录像", true), stop = Button("停止并保存"), browse = Button("选择…"), export = Button("导出 MP4"), open = Button("打开录像目录"), load = Button("载入录像目录"), diagnostics = Button("诊断日志");
    private readonly Label status = Label("准备就绪", 11, true), timer = Label("00:00:00", 28, true), saved = Label("0 段 · 0 MB", 12), disk = Label("正在检查磁盘…", 10), message = Label("先选择摄像头，预览后即可开始录像。", 10), foot = Label("每分钟独立保存一段；停止后可合并导出 MP4。", 10);
    private readonly PreviewSurface preview = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    private readonly ListView history = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, BorderStyle = BorderStyle.None, HeaderStyle = ColumnHeaderStyle.Nonclickable };
    private readonly System.Windows.Forms.Timer ticker = new() { Interval = 750 };
    private readonly Button pause = Button("暂停录像"), play = Button("播放录像"), delete = Button("删除录像");
    private readonly HashSet<string> readingDirs = new(StringComparer.OrdinalIgnoreCase);
    private PlaybackForm? playerWindow;
    private readonly Button viewSettings = Button("设置");
    private readonly Label libraryTitle = Label("录像列表", 12, true);
    private List<string> libraryDirs = [];
    private bool scanningLibrary, updatingHistory;
    private string historySignature = "";
    private string? lastReportedStatus;
    private string? ffmpeg, activeDir, selectedDir;
    private SessionState? current;
    private Process? previewProcess;
    private Task<string>? previewError;
    private string? previewFile;
    private DateTime previewStamp;
    private DateTimeOffset launchedAt;
    private bool busy, closing, initialized, exporting;
    private int deviceGeneration, tickCount;
    private bool CaptureRunning => (current is not null && !current.IsFinal && (Store.WorkerAlive(current) || Store.CaptureAlive(current))) || (activeDir is not null && current is null && (DateTimeOffset.Now - launchedAt).TotalSeconds < 15);

    public MainForm(bool verification = false)
    {
        this.verification = verification;
        Text = "USB录像助手"; Font = new Font("Microsoft YaHei UI", 9F); ForeColor = Ink;
        BackColor = Color.FromArgb(244, 246, 249); StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi; ClientSize = new Size(1240, 940); MinimumSize = new Size(1040, 760);
        BuildLayout();
        Shown += async (_, _) =>
        {
            try { ffmpeg = await Task.Run(() => Ffmpeg.Find()); }
            catch (Exception e) { ShowError("录像引擎准备失败：" + e.Message); }
            output.Text = settings.OutputRoot;
            quality.Items.AddRange(["标准 · 文件适中", "清晰 · 文件较大", "省空间"]); quality.SelectedIndex = settings.Crf == 18 ? 1 : settings.Crf == 28 ? 2 : 0;
            segment.Items.AddRange(["1 分钟（推荐）", "5 分钟", "10 分钟"]); segment.SelectedIndex = settings.SegmentSeconds == 300 ? 1 : settings.SegmentSeconds == 600 ? 2 : 0;
            rotation.Items.AddRange(["不旋转", "顺时针 90°", "顺时针 180°", "顺时针 270°"]); rotation.SelectedIndex = settings.Rotation switch { 90 => 1, 180 => 2, 270 => 3, _ => 0 };
            mirror.Checked = settings.Mirror;
            string? pointer = Store.Read<string>(Store.ActivePath);
            if (pointer is not null && Directory.Exists(pointer)) { activeDir = pointer; selectedDir = pointer; current = Store.Read<SessionState>(Path.Combine(pointer, "session.json")); }
            initialized = true; ticker.Start(); Tick(); await RefreshLibraryAsync();
            await RefreshDevicesAsync();
        };
        refresh.Click += async (_, _) => await RefreshDevicesAsync();
        camera.SelectedIndexChanged += async (_, _) => { if (!initialized || busy) return; await StopPreviewAsync(); await RefreshModesAsync(); };
        mode.SelectedIndexChanged += async (_, _) => { if (previewProcess is not null) await StopPreviewAsync(); };
        mirror.CheckedChanged += async (_, _) => { if (!initialized || busy) return; await ChangeTransformAsync(mirror.Checked, settings.Rotation); };
        rotation.SelectedIndexChanged += async (_, _) => { if (!initialized || busy || rotation.SelectedIndex < 0) return; await ChangeTransformAsync(settings.Mirror, rotation.SelectedIndex * 90); };
        previewButton.Click += async (_, _) => { if (previewProcess is not null) await StopPreviewAsync(); else await StartPreviewAsync(); };
        preview.Click += async (_, _) => await TogglePreviewAsync();
        preview.KeyDown += async (_, e) => { if (e.KeyCode is Keys.Enter or Keys.Space) { e.Handled = e.SuppressKeyPress = true; await TogglePreviewAsync(); } };
        pause.Click += (_, _) => RequestPauseOrResume();
        play.Click += async (_, _) => await PlaySelectedAsync();
        delete.Click += (_, _) => DeleteSelected();
        audio.SelectionChangeCommitted += (_, _) => { if (audio.SelectedItem is CaptureDevice d) { settings.AudioId = d.Id; SaveSettings(); } };
        mode.SelectionChangeCommitted += (_, _) => { if (mode.SelectedItem is CaptureMode m) { settings.Mode = m; settings.ModeChosen = true; settings.CameraId = (camera.SelectedItem as CaptureDevice)?.Id ?? ""; SaveSettings(); } };
        record.Click += async (_, _) => await StartRecordingAsync(); stop.Click += (_, _) => RequestStop();
        browse.Click += (_, _) => ChooseOutput();
        open.Click += (_, _) => OpenDirectory(selectedDir ?? activeDir ?? settings.OutputRoot);
        export.Click += async (_, _) => await ExportAsync();
        load.Click += (_, _) => LoadDirectory();
        reload.Click += async (_, _) => await RefreshLibraryAsync();
        diagnostics.Click += (_, _) => ShowDiagnostics();
        history.SelectedIndexChanged += (_, _) => { if (updatingHistory) return; if (history.SelectedItems.Count == 1) selectedDir = history.SelectedItems[0].Tag as string; UpdateControls(); };
        history.DoubleClick += async (_, _) => { if (play.Enabled) await PlaySelectedAsync(); };
        history.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Delete && delete.Enabled) { e.Handled = e.SuppressKeyPress = true; DeleteSelected(); }
            else if (e.KeyCode == Keys.Enter && play.Enabled) { e.Handled = e.SuppressKeyPress = true; await PlaySelectedAsync(); }
        };
        var menu = new ContextMenuStrip();
        var playItem = menu.Items.Add("播放录像", null, async (_, _) => await PlaySelectedAsync());
        menu.Items.Add("打开录像目录", null, (_, _) => { if (selectedDir is not null) OpenDirectory(selectedDir); });
        var deleteItem = menu.Items.Add("删除录像（移到回收站）", null, (_, _) => DeleteSelected());
        menu.Opening += (_, e) => { UpdateControls(); playItem.Enabled = play.Enabled; deleteItem.Enabled = delete.Enabled; e.Cancel = selectedDir is null; };
        history.MouseDown += (_, e) => { if (e.Button == MouseButtons.Right && history.GetItemAt(e.X, e.Y) is ListViewItem item) { item.Selected = item.Focused = true; selectedDir = item.Tag as string; } };
        history.ContextMenuStrip = menu;
        viewSettings.Click += (_, _) => ShowSettingsMenu();
        ticker.Tick += (_, _) => Tick();
        FormClosing += OnClosing;
    }

    private static ComboBox Combo(string accessible) => new() { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, IntegralHeight = false, DropDownHeight = 260, AccessibleName = accessible, Margin = new Padding(0, 0, 0, 12) };
    private static Label Label(string text, float size = 10, bool bold = false) => new() { Text = text, AutoSize = true, Font = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular), ForeColor = size < 11 ? Muted : Ink, Margin = Padding.Empty, TextAlign = ContentAlignment.MiddleLeft };
    private static Button Button(string text, bool primary = false) => new()
    {
        Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(12, 7, 12, 7), FlatStyle = FlatStyle.Flat,
        BackColor = primary ? Blue : Color.White, ForeColor = primary ? Color.White : Ink, UseVisualStyleBackColor = false, Margin = new Padding(0, 0, 8, 0), Cursor = Cursors.Hand
    };

    private void BuildLayout()
    {
        var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var root = new TableLayoutPanel { Padding = new Padding(24, 18, 24, 14), ColumnCount = 1, RowCount = 4, BackColor = BackColor };
        for (int i = 0; i < 4; i++) root.RowStyles.Add(new(SizeType.Absolute, 0));
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = Padding.Empty };
        header.ColumnStyles.Add(new(SizeType.Percent, 100)); header.ColumnStyles.Add(new(SizeType.AutoSize));
        header.Controls.Add(Label("USB录像助手", 22, true), 0, 0);
        header.Controls.Add(Label("专心记录，随录随存。免费使用，不限录制时长。", 10), 0, 1);
        var headerActions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        status.ForeColor = Blue; status.Padding = new Padding(14, 9, 14, 9); status.BackColor = Color.FromArgb(229, 237, 251);
        headerActions.Controls.Add(status); headerActions.Controls.Add(viewSettings); header.Controls.Add(headerActions, 1, 0); header.SetRowSpan(headerActions, 2);
        root.Controls.Add(header, 0, 0);
        var center = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = new Padding(0, 10, 0, 14) };
        center.ColumnStyles.Add(new(SizeType.Percent, 100)); center.ColumnStyles.Add(new(SizeType.Absolute, 306));
        var main = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Margin = new Padding(0, 0, 20, 0) };
        main.RowStyles.Add(new(SizeType.Absolute, 0)); main.RowStyles.Add(new(SizeType.Absolute, 58)); main.RowStyles.Add(new(SizeType.Absolute, 48)); main.RowStyles.Add(new(SizeType.Percent, 100));
        main.Controls.Add(preview, 0, 0);
        var metrics = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty, Padding = new Padding(0, 8, 0, 0) };
        metrics.ColumnStyles.Add(new(SizeType.Percent, 60)); metrics.ColumnStyles.Add(new(SizeType.Percent, 40));
        timer.Font = new Font("Consolas", 29, FontStyle.Bold); metrics.Controls.Add(timer, 0, 0);
        saved.Anchor = AnchorStyles.Right | AnchorStyles.Top; saved.Margin = new Padding(0, 10, 0, 0); metrics.Controls.Add(saved, 1, 0); main.Controls.Add(metrics, 0, 1);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        actions.Controls.AddRange([record, pause, stop, previewButton]); main.Controls.Add(actions, 0, 2);
        message.Dock = DockStyle.Fill; message.AutoSize = false; message.AutoEllipsis = true; main.Controls.Add(message, 0, 3); center.Controls.Add(main, 0, 0);
        var sidebar = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Padding = new Padding(18, 15, 18, 10), Margin = Padding.Empty, AutoScroll = true };
        var fields = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1 };
        void Add(Control c) { int row = fields.RowCount++; fields.RowStyles.Add(new(SizeType.AutoSize)); c.Dock = DockStyle.Top; fields.Controls.Add(c, 0, row); }
        void Caption(string t) { var l = Label(t, 9); l.Margin = new Padding(0, 4, 0, 6); Add(l); }
        var fieldHead = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 0, 0, 6) };
        fieldHead.ColumnStyles.Add(new(SizeType.Percent, 100)); fieldHead.ColumnStyles.Add(new(SizeType.AutoSize)); fieldHead.Controls.Add(Label("录制设置", 12, true), 0, 0);
        refresh.Padding = new Padding(5, 2, 5, 2); refresh.Font = new Font(Font.FontFamily, 8.5F); refresh.Margin = Padding.Empty; fieldHead.Controls.Add(refresh, 1, 0); Add(fieldHead);
        Caption("摄像头"); Add(camera); Caption("画面格式"); Add(mode);
        var transform = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Margin = Padding.Empty };
        transform.ColumnStyles.Add(new(SizeType.Percent, 48)); transform.ColumnStyles.Add(new(SizeType.Percent, 52));
        transform.Controls.Add(mirror, 0, 0); rotation.Dock = DockStyle.Fill; rotation.Margin = new Padding(0, 0, 0, 10); transform.Controls.Add(rotation, 1, 0); Add(transform);
        Caption("声音"); Add(audio);
        var pair = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Margin = Padding.Empty };
        pair.ColumnStyles.Add(new(SizeType.Percent, 50)); pair.ColumnStyles.Add(new(SizeType.Percent, 50));
        var ql = Label("画质", 9); ql.Margin = new Padding(0, 4, 0, 6); pair.Controls.Add(ql, 0, 0);
        var sl = Label("分段保存", 9); sl.Margin = new Padding(0, 4, 0, 6); pair.Controls.Add(sl, 1, 0);
        quality.Margin = new Padding(0, 0, 8, 10); pair.Controls.Add(quality, 0, 1); pair.Controls.Add(segment, 1, 1); Add(pair);
        Caption("保存位置"); output.Margin = new Padding(0, 0, 0, 6); Add(output);
        browse.Padding = new Padding(8, 3, 8, 3); browse.Margin = new Padding(0, 0, 0, 8); Add(browse);
        disk.AutoSize = false; disk.Height = 58; disk.Margin = new Padding(0, 4, 0, 8); Add(disk);
        var tip = Label("分段直接写入磁盘。", 9); tip.Margin = new Padding(0, 8, 0, 0); Add(tip);
        sidebar.Controls.Add(fields); center.Controls.Add(sidebar, 1, 0); root.Controls.Add(center, 0, 1);
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty, BackColor = Color.White, Padding = new Padding(12, 10, 12, 6) };
        bottom.RowStyles.Add(new(SizeType.Absolute, 42)); bottom.RowStyles.Add(new(SizeType.Percent, 100));
        var historyHead = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty };
        historyHead.ColumnStyles.Add(new(SizeType.Percent, 100)); historyHead.ColumnStyles.Add(new(SizeType.AutoSize)); historyHead.Controls.Add(libraryTitle, 0, 0);
        var historyActions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        load.Text = "添加录像目录";
        foreach (var button in new[] { reload, load, open, play, export, delete, diagnostics }) { button.Font = new Font(Font.FontFamily, 9F); button.Padding = new Padding(7, 4, 7, 4); historyActions.Controls.Add(button); }
        historyHead.Controls.Add(historyActions, 1, 0); bottom.Controls.Add(historyHead, 0, 0);
        history.Columns.Add("开始时间", 150); history.Columns.Add("来源", 240); history.Columns.Add("录制时长", 110); history.Columns.Add("占用空间", 120); history.Columns.Add("状态", 200);
        bottom.Controls.Add(history, 0, 1); root.Controls.Add(bottom, 0, 2);
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty };
        footer.ColumnStyles.Add(new(SizeType.Percent, 100)); footer.ColumnStyles.Add(new(SizeType.AutoSize));
        foot.Dock = DockStyle.Fill; foot.AutoSize = false; foot.TextAlign = ContentAlignment.BottomLeft; footer.Controls.Add(foot, 0, 0);
        var brand = Label("FC出品", 10, true); brand.Anchor = AnchorStyles.Bottom | AnchorStyles.Right; brand.ForeColor = Blue; footer.Controls.Add(brand, 1, 0); root.Controls.Add(footer, 0, 3);
        viewport.Controls.Add(root); Controls.Add(viewport);
        void Reflow()
        {
            float scale = DeviceDpi / 96f;
            int width = Math.Max(viewport.ClientSize.Width - SystemInformation.VerticalScrollBarWidth, (int)(1000 * scale));
            root.Width = width; center.ColumnStyles[1].Width = 306 * scale;
            int previewWidth = width - root.Padding.Horizontal - (int)(326 * scale);
            int previewHeight = (int)Math.Round(Math.Max(1, previewWidth) * 9d / 16);
            main.RowStyles[0].Height = previewHeight;
            main.RowStyles[1].Height = 58 * scale; main.RowStyles[2].Height = 48 * scale;
            int centerHeight = Math.Max(previewHeight + (int)(144 * scale), (int)(550 * scale));
            root.RowStyles[0].Height = 64 * scale; root.RowStyles[1].Height = centerHeight + 24 * scale;
            root.RowStyles[2].Height = 176 * scale; root.RowStyles[3].Height = 30 * scale;
            root.Height = root.Padding.Vertical + (int)root.RowStyles.Cast<RowStyle>().Sum(x => x.Height);
            viewport.AutoScrollMinSize = new Size(root.Width, root.Height);
        }
        viewport.ClientSizeChanged += (_, _) => Reflow(); DpiChanged += (_, _) => BeginInvoke((Action)Reflow);
        Shown += (_, _) => { var area = Screen.FromControl(this).WorkingArea; Size = new Size(Math.Min(Width, area.Width - 24), Math.Min(Height, area.Height - 44)); Reflow(); };
        Reflow();
        foreach (var button in new[] { refresh, reload, previewButton, record, pause, stop, browse, export, open, play, delete, load, diagnostics, viewSettings }) button.FlatAppearance.BorderColor = Color.FromArgb(209, 217, 228);
        record.FlatAppearance.BorderSize = 0;
    }

    private void ShowSettingsMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("关于 USB录像助手 / 开源许可", null, (_, _) =>
        {
            using var dialog = new Form { Text = "USB录像助手 · 关于与许可", Size = new Size(800, 580), StartPosition = FormStartPosition.CenterParent, Font = Font };
            dialog.Controls.Add(new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, Text = "USB录像助手 1.2.0\r\nFC出品\r\n\r\n" + BundledEngine.Notices() }); dialog.ShowDialog(this);
        });
        menu.Closed += (_, _) => menu.Dispose(); menu.Show(viewSettings, new Point(0, viewSettings.Height));
    }

    private async Task ChangeTransformAsync(bool mirror, int rotation)
    {
        if (CaptureRunning || busy) return;
        bool restart = previewProcess is not null;
        busy = true; UpdateControls();
        try { await StopPreviewAsync(clearSurface: false); settings.Mirror = mirror; settings.Rotation = rotation; SaveSettings(); }
        finally { busy = false; UpdateControls(); }
        if (restart) await StartPreviewAsync();
        message.Text = $"画面设置：{(mirror ? "水平镜像，" : "")}顺时针 {rotation}°。预览和新录像同时生效。";
    }

    private async Task RefreshLibraryAsync()
    {
        if (scanningLibrary || closing) return;
        scanningLibrary = true; UpdateControls();
        string[] roots = new[] { settings.OutputRoot }.Concat(settings.LibraryRoots)
            .Concat(verification ? [] : new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "USB录像") }).ToArray();
        string[] known = settings.RecentSessions.ToArray();
        try
        {
            var scan = await Task.Run(() => RecordingLibrary.Discover(roots, known));
            if (closing || IsDisposed) return;
            libraryDirs = scan.Directories.ToList();
            if (activeDir is not null && Directory.Exists(activeDir) && !libraryDirs.Contains(activeDir, StringComparer.OrdinalIgnoreCase)) libraryDirs.Insert(0, activeDir);
            selectedDir ??= libraryDirs.FirstOrDefault();
            libraryTitle.Text = $"录像列表 · {libraryDirs.Count}";
            if (scan.Limited) message.Text = "录像目录较多或层级超过 5 层，请添加更具体的录像目录继续识别。";
            playerWindow?.SetPlaylist(PlayableItems());
            RefreshHistory(); UpdateControls();
        }
        catch (Exception e) { if (!IsDisposed) message.Text = "录像目录扫描失败：" + e.Message; }
        finally { scanningLibrary = false; if (!IsDisposed) UpdateControls(); }
    }

    private PlaybackItem[] PlayableItems() => libraryDirs.Where(Directory.Exists).Where(d => Store.Segments(d).Length > 0)
        .Where(d => { var state = Store.Read<SessionState>(Path.Combine(d, "session.json")); return !Store.WorkerAlive(state) && !Store.CaptureAlive(state); })
        .Select(PlaybackItem.FromDirectory).ToArray();
    private bool IsReading(string dir) => readingDirs.Contains(dir) || playerWindow?.Uses(dir) == true;

    internal static void VerifyLayout(string report)
    {
        using var form = new MainForm(true);
        using var clock = new System.Windows.Forms.Timer { Interval = 1000 };
        int stage = 0; var sizes = new List<object>(); var elapsed = Stopwatch.StartNew();
        clock.Tick += (_, _) =>
        {
            try
            {
                if (elapsed.Elapsed.TotalSeconds > 30) throw new Exception("界面初始化超时");
                if (!form.initialized || form.busy || form.scanningLibrary || form.ffmpeg is null) return;
                var size = form.preview.ClientSize;
                if (size.Width < 500 || Math.Abs(size.Width - size.Height * 16d / 9) > 2) throw new Exception($"预览区不是 16:9：{size}");
                if (form.disk.Parent != form.output.Parent) throw new Exception("磁盘属性未放在保存目录设置区");
                if (!form.Text.StartsWith("USB录像助手")) throw new Exception("软件名称不一致");
                sizes.Add(new { windowWidth = form.Width, windowHeight = form.Height, previewWidth = size.Width, previewHeight = size.Height });
                if (stage++ == 0) { form.Size = form.MinimumSize; return; }
                form.settings.Mirror = true; form.settings.Rotation = 180;
                var config = form.GetConfig();
                if (!config.Mirror || config.Rotation != 180) throw new Exception("设置未传入实际录制配置");
                Store.Write(report, new { passed = true, sizes, diskByDirectory = true, transformSettingsConnected = true });
                clock.Stop(); form.Close();
            }
            catch (Exception e) { Environment.ExitCode = 1; Store.Write(report, new { passed = false, error = e.ToString() }); clock.Stop(); form.Close(); }
        };
        form.Shown += (_, _) => clock.Start(); Application.Run(form);
    }

    private async Task RefreshDevicesAsync()
    {
        if (busy || CaptureRunning) return;
        busy = true; UpdateControls();
        try
        {
            await StopPreviewAsync();
            if (ffmpeg is null) { message.Text = "内置录像引擎不可用，请重新复制完整的 USB录像助手.exe。"; return; }
            var devices = await Ffmpeg.DevicesAsync(ffmpeg);
            camera.Items.Clear(); audio.Items.Clear();
            camera.Items.AddRange(devices.Where(d => !d.IsAudio).Cast<object>().ToArray()); camera.Items.Add(CaptureDevice.Demo);
            audio.Items.Add(CaptureDevice.Silent); audio.Items.AddRange(devices.Where(d => d.IsAudio).Cast<object>().ToArray());
            camera.SelectedIndex = Math.Max(0, Array.FindIndex(camera.Items.Cast<CaptureDevice>().ToArray(), x => x.Id == settings.CameraId));
            string audioId = settings.AudioId == "__auto__" ? CaptureDefaults.PreferredAudio((CaptureDevice)camera.SelectedItem!, devices).Id : settings.AudioId;
            audio.SelectedIndex = Math.Max(0, Array.FindIndex(audio.Items.Cast<CaptureDevice>().ToArray(), x => x.Id == audioId));
            if (!CaptureRunning) message.Text = devices.Any(d => !d.IsAudio) ? "设备已就绪。可先预览画面，再开始录像。" : "未找到摄像头。请连接 USB 摄像头后刷新；演示信号可用于测试。";
        }
        catch (Exception e) { message.Text = "设备扫描失败：" + e.Message; }
        finally { busy = false; await RefreshModesAsync(); UpdateControls(); }
    }

    private async Task RefreshModesAsync()
    {
        int generation = ++deviceGeneration;
        if (camera.SelectedItem is not CaptureDevice d || ffmpeg is null) return;
        mode.Enabled = false;
        try
        {
            var modes = await Ffmpeg.ModesAsync(ffmpeg, d);
            if (generation != deviceGeneration || IsDisposed) return;
            mode.Items.Clear(); mode.Items.AddRange(modes.Cast<object>().ToArray());
            int savedMode = d.Id == settings.CameraId && settings.ModeChosen ? modes.IndexOf(settings.Mode) : -1;
            mode.SelectedIndex = savedMode >= 0 ? savedMode : Math.Max(0, modes.IndexOf(CaptureDefaults.PreferredMode(modes)));
            if (d.Id == CaptureDevice.Demo.Id) audio.SelectedIndex = 0;
            else if (settings.AudioId == "__auto__")
            {
                var preferred = CaptureDefaults.PreferredAudio(d, audio.Items.Cast<CaptureDevice>());
                audio.SelectedIndex = Math.Max(0, audio.Items.IndexOf(preferred));
            }
        }
        catch (Exception e) { mode.Items.Clear(); mode.Items.Add(CaptureMode.Auto); mode.SelectedIndex = 0; message.Text = "使用设备默认格式。格式查询失败：" + e.Message; }
        finally { UpdateControls(); }
    }

    private SessionConfig GetConfig() => new()
    {
        Ffmpeg = ffmpeg ?? throw new InvalidOperationException("未找到 FFmpeg。"),
        Camera = camera.SelectedItem as CaptureDevice ?? throw new InvalidOperationException("请选择摄像头。"),
        Audio = (camera.SelectedItem as CaptureDevice)?.Id == CaptureDevice.Demo.Id ? CaptureDevice.Silent : audio.SelectedItem as CaptureDevice ?? CaptureDevice.Silent,
        Mode = mode.SelectedItem as CaptureMode ?? CaptureMode.Auto,
        SegmentSeconds = segment.SelectedIndex == 1 ? 300 : segment.SelectedIndex == 2 ? 600 : 60,
        Crf = quality.SelectedIndex == 1 ? 18 : quality.SelectedIndex == 2 ? 28 : 23,
        IsVerification = verification, Mirror = settings.Mirror, Rotation = settings.Rotation
    };

    private async Task StartPreviewAsync()
    {
        if (busy || CaptureRunning) return;
        try
        {
            var config = GetConfig();
            string dir = Path.Combine(Store.DataRoot, "preview"); Directory.CreateDirectory(dir);
            previewFile = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".jpg"); previewStamp = DateTime.MinValue;
            previewProcess = new Process { StartInfo = Ffmpeg.StartInfo(config.Ffmpeg, Ffmpeg.PreviewArgs(config, previewFile), true) };
            previewProcess.Start(); previewError = previewProcess.StandardError.ReadToEndAsync(); _ = previewProcess.StandardOutput.ReadToEndAsync();
            message.Text = config.Camera.Id == CaptureDevice.Demo.Id ? "正在预览演示信号，不会保存录像。" : "正在预览，不会保存录像。";
            preview.Caption = "正在打开画面…";
        }
        catch (Exception e) { message.Text = e.Message; await StopPreviewAsync(); }
        UpdateControls();
    }

    private async Task StopPreviewAsync(bool clearSurface = true)
    {
        var p = previewProcess; previewProcess = null;
        if (p is not null)
        {
            try
            {
                if (!p.HasExited)
                {
                    await p.StandardInput.WriteLineAsync("q"); await p.StandardInput.FlushAsync();
                    using var timeout = new CancellationTokenSource(1800);
                    try { await p.WaitForExitAsync(timeout.Token); } catch (OperationCanceledException) { p.Kill(true); await p.WaitForExitAsync(); }
                }
            }
            catch { try { if (!p.HasExited) p.Kill(true); } catch { } }
            finally { p.Dispose(); }
        }
        if (previewFile is not null) { try { File.Delete(previewFile); } catch { } previewFile = null; }
        if (clearSurface && !CaptureRunning) { preview.SetImage(null); preview.Caption = "画面预览"; }
        UpdateControls();
    }

    private async Task StartRecordingAsync()
    {
        if (busy || CaptureRunning) return;
        busy = true; UpdateControls();
        try
        {
            var config = GetConfig();
            Directory.CreateDirectory(settings.OutputRoot);
            long? free = Store.FreeBytes(settings.OutputRoot);
            if (free.HasValue && free < 512L * 1024 * 1024) throw new IOException("可用空间不足 512 MB，请更换保存位置或释放空间。");
            await StopPreviewAsync(false);
            string dir = Path.Combine(settings.OutputRoot, $"录像_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{Guid.NewGuid().ToString("N")[..4]}");
            Directory.CreateDirectory(dir); Store.Write(Path.Combine(dir, "config.json"), config);
            Store.Write(Store.ActivePath, dir);
            Remember(dir);
            using var worker = Program.StartSelf("--worker", dir);
            activeDir = selectedDir = dir; current = null; launchedAt = DateTimeOffset.Now; previewStamp = DateTime.MinValue; lastReportedStatus = null; timer.Text = "00:00:00";
            settings.CameraId = config.Camera.Id;
            if (config.Camera.Id != CaptureDevice.Demo.Id) settings.AudioId = config.Audio.Id;
            settings.SegmentSeconds = config.SegmentSeconds; settings.Crf = config.Crf; settings.Mode = config.Mode; settings.ModeChosen = true; SaveSettings();
            message.Text = "正在启动录制。每段录像会直接写入保存目录。";
            RefreshHistory();
        }
        catch (Exception e) { ShowError(e.Message); }
        finally { busy = false; UpdateControls(); }
    }

    private void RequestStop()
    {
        if (activeDir is null) return;
        try
        {
            if (current is not null && !Store.WorkerAlive(current) && Store.CaptureAlive(current))
            {
                using var p = Process.GetProcessById(current.FfmpegPid); p.Kill(true);
                message.Text = "录制进程已结束，已写入的分段保留。请检查最后一段。";
            }
            else { File.WriteAllText(Path.Combine(activeDir, "stop.request"), "stop"); message.Text = "正在保存最后一段，请稍候…"; stop.Enabled = false; }
        }
        catch (Exception e) { ShowError("停止失败：" + e.Message); }
    }

    private void Tick()
    {
        if (!initialized || closing) return;
        try
        {
            if (activeDir is not null)
            {
                current = Store.Read<SessionState>(Path.Combine(activeDir, "session.json")) ?? current;
                if (current is not null)
                {
                    bool worker = Store.WorkerAlive(current), capture = Store.CaptureAlive(current);
                    if (!current.IsFinal && !worker && !capture)
                    {
                        current.Status = "interrupted"; current.Note = "上次录像意外结束，已有分段已保留。请检查最后一段后导出。"; current.EndedAt = DateTimeOffset.Now;
                        var m = Store.Measure(activeDir); current.Bytes = m.Bytes; current.SegmentCount = m.Count; Store.Write(Path.Combine(activeDir, "session.json"), current);
                    }
                    if (current.Status != lastReportedStatus || CaptureRunning) message.Text = !worker && capture ? "录制管理进程已退出。请点击停止，保存已有分段后重新录制。" : current.Note;
                    lastReportedStatus = current.Status;
                    timer.Text = current.IsFinal ? "00:00:00" : Store.Duration(current.MediaSeconds); saved.Text = $"{current.SegmentCount} 段 · {Store.Size(current.Bytes)}";
                    bool stalled = worker && !current.IsFinal && (DateTimeOffset.Now - current.UpdatedAt).TotalSeconds > 10;
                    status.Text = stalled ? "录制状态无响应" : StatusText(current.Status);
                    status.ForeColor = CaptureRunning ? Red : current.Status is "error" or "interrupted" ? Red : Blue;
                    status.BackColor = CaptureRunning ? Color.FromArgb(254, 234, 237) : Color.FromArgb(229, 237, 251);
                    if (stalled) message.Text = "超过 10 秒未收到状态更新，请检查保存磁盘或查看诊断日志。";
                    if (previewProcess is null) { ReadPreview(Path.Combine(activeDir, "preview.jpg")); preview.Caption = current.Status == "paused" ? "已暂停 · 当前分段已保存" : CaptureRunning ? "录像预览 · 2 fps" : "已停止 · 最后一帧"; }
                }
                else if (!CaptureRunning) { status.Text = "启动失败"; message.Text = "独立进程未返回状态，请查看录像目录和诊断日志。"; }
                else status.Text = "正在启动";
            }
            if (previewProcess is not null)
            {
                if (previewProcess.HasExited)
                {
                    string detail = previewError?.IsCompletedSuccessfully == true ? previewError.Result : "";
                    message.Text = "预览已结束。请检查设备是否被占用或尝试自动格式。";
                    if (detail.Length > 0) { try { File.WriteAllText(Path.Combine(Store.DataRoot, "preview-last.log"), detail); } catch { } }
                    previewProcess.Dispose(); previewProcess = null; preview.Caption = "预览未连接";
                }
                else if (previewFile is not null) { ReadPreview(previewFile); preview.Caption = "预览画面 · 未保存"; }
            }
            long? free = Store.FreeBytes(CaptureRunning && activeDir is not null ? activeDir : settings.OutputRoot);
            disk.Text = DiskDescription(CaptureRunning && activeDir is not null ? activeDir : settings.OutputRoot, free);
            foot.Text = CaptureRunning ? "录制进程独立运行；关闭界面后也可继续录制。" : "分段随录随存。突发断电仍可能损失系统缓存和最后几帧。";
            if (++tickCount % 4 == 0) RefreshHistory();
            if (tickCount % 20 == 0) _ = RefreshLibraryAsync();
            UpdateControls();
        }
        catch (Exception e) { message.Text = "状态读取失败：" + e.Message; }
    }

    private void ReadPreview(string file)
    {
        try
        {
            var stamp = File.GetLastWriteTimeUtc(file); if (stamp <= previewStamp) return;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var image = Image.FromStream(stream); preview.SetImage(new Bitmap(image)); previewStamp = stamp;
            preview.Caption = "";
        }
        catch { }
    }

    private void UpdateControls()
    {
        bool running = CaptureRunning;
        viewSettings.Enabled = !busy;
        camera.Enabled = audio.Enabled = quality.Enabled = segment.Enabled = browse.Enabled = refresh.Enabled = !running && !busy;
        audio.Enabled &= (camera.SelectedItem as CaptureDevice)?.Id != CaptureDevice.Demo.Id;
        mode.Enabled = !running && !busy && mode.Items.Count > 0;
        mirror.Enabled = rotation.Enabled = !running && !busy;
        record.Enabled = !running && !busy && ffmpeg is not null && camera.SelectedItem is not null;
        stop.Enabled = running && activeDir is not null && !File.Exists(Path.Combine(activeDir, "stop.request"));
        pause.Text = current?.Status == "paused" ? "继续录像" : current?.Status == "pausing" ? "正在暂停…" : "暂停录像";
        pause.Enabled = running && current?.Status is "recording" or "paused" && activeDir is not null && !File.Exists(Path.Combine(activeDir, "pause.request")) && !File.Exists(Path.Combine(activeDir, "resume.request")) && !File.Exists(Path.Combine(activeDir, "stop.request"));
        preview.Cursor = running ? Cursors.Default : Cursors.Hand; preview.TabStop = !running;
        previewButton.Enabled = !running && !busy && ffmpeg is not null; previewButton.Text = previewProcess is null ? "预览画面" : "关闭预览";
        record.BackColor = running ? Color.FromArgb(214, 220, 230) : Blue;
        var s = selectedDir is null ? null : Store.Read<SessionState>(Path.Combine(selectedDir, "session.json"));
        bool selectedReady = selectedDir is not null && Directory.Exists(selectedDir) && !Store.WorkerAlive(s) && !Store.CaptureAlive(s);
        export.Enabled = (selectedDir is null || !IsReading(selectedDir)) && !exporting && !busy && ffmpeg is not null && selectedReady && Store.Segments(selectedDir!).Length > 0;
        play.Enabled = !exporting && !busy && ffmpeg is not null && selectedReady && Store.Segments(selectedDir!).Length > 0;
        delete.Enabled = !busy && selectedReady && !IsReading(selectedDir!);
        open.Enabled = true; reload.Enabled = !scanningLibrary && !busy;
    }

    private void ChooseOutput()
    {
        using var dialog = new FolderBrowserDialog { Description = "选择录像保存位置", UseDescriptionForTitle = true, SelectedPath = settings.OutputRoot };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        settings.OutputRoot = dialog.SelectedPath; output.Text = dialog.SelectedPath; SaveSettings(); Tick(); _ = RefreshLibraryAsync();
    }
    private void LoadDirectory()
    {
        using var dialog = new FolderBrowserDialog { Description = "选择单次录像目录或包含多次录像的上级目录，将自动识别", UseDescriptionForTitle = true, SelectedPath = settings.OutputRoot };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (!settings.LibraryRoots.Contains(dialog.SelectedPath, StringComparer.OrdinalIgnoreCase)) settings.LibraryRoots.Add(dialog.SelectedPath);
        if (Store.Segments(dialog.SelectedPath).Length > 0) { selectedDir = dialog.SelectedPath; Remember(selectedDir); }
        SaveSettings(); _ = RefreshLibraryAsync();
    }
    private void Remember(string dir)
    {
        settings.RecentSessions.RemoveAll(x => string.Equals(x, dir, StringComparison.OrdinalIgnoreCase));
        settings.RecentSessions.Insert(0, dir); settings.RecentSessions = settings.RecentSessions.Take(500).ToList();
        if (!libraryDirs.Contains(dir, StringComparer.OrdinalIgnoreCase)) libraryDirs.Insert(0, dir);
        SaveSettings();
    }
    private static string DiskDescription(string path, long? free)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!);
            return $"{drive.Name}  {drive.VolumeLabel} · {drive.DriveFormat}\n可用 {Store.Size(free ?? drive.AvailableFreeSpace)} / 总计 {Store.Size(drive.TotalSize)}";
        }
        catch { return free.HasValue ? $"所选位置可用 {Store.Size(free.Value)}" : "所选位置磁盘信息暂不可用"; }
    }
    private void SaveSettings() { try { Store.SaveSettings(settings); } catch (Exception e) { message.Text = "偏好设置未能保存：" + e.Message; } }

    private void RefreshHistory()
    {
        if (history.ContextMenuStrip?.Visible == true) return;
        var directories = libraryDirs.Where(Directory.Exists).ToArray();
        string signature = string.Join("|", directories.Select(d => d + ":" + File.GetLastWriteTimeUtc(Path.Combine(d, "session.json")).Ticks + ":" + Store.Measure(d).Bytes)) + selectedDir;
        if (signature == historySignature) return;
        historySignature = signature; updatingHistory = true;
        history.BeginUpdate();
        try
        {
            history.Items.Clear();
            foreach (var dir in directories)
            {
                var s = Store.Read<SessionState>(Path.Combine(dir, "session.json")); var c = Store.Read<SessionConfig>(Path.Combine(dir, "config.json"));
                var item = new ListViewItem(s?.StartedAt.LocalDateTime.ToString("MM-dd HH:mm:ss") ?? Path.GetFileName(dir)) { Tag = dir };
                var m = Store.Measure(dir);
                string stateText = s is null ? "可导出" : !s.IsFinal && !Store.WorkerAlive(s) && !Store.CaptureAlive(s) ? "中断 · 分段已保留" : StatusText(s.Status);
                item.SubItems.Add(c?.Camera.Id == CaptureDevice.Demo.Id ? "演示信号（测试）" : c?.Camera.Name ?? "录像分段"); item.SubItems.Add(Store.Duration(s?.MediaSeconds ?? 0)); item.SubItems.Add(Store.Size(m.Bytes)); item.SubItems.Add(stateText);
                history.Items.Add(item); if (dir == selectedDir) item.Selected = true;
            }
        }
        finally { history.EndUpdate(); updatingHistory = false; }
    }

    private async Task ExportAsync()
    {
        if (selectedDir is null || ffmpeg is null || exporting) return;
        string dir = selectedDir;
        using var dialog = new SaveFileDialog { Title = "合并导出 MP4（保留原始分段）", Filter = "MP4 视频|*.mp4", InitialDirectory = dir, FileName = "录像_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".mp4", OverwritePrompt = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (File.Exists(dialog.FileName)) { ShowError("为保护已有文件，请使用一个新的文件名。"); return; }
        exporting = true; readingDirs.Add(dir); UpdateControls(); string old = export.Text; export.Text = "正在导出…";
        try
        {
            await Ffmpeg.ExportAsync(ffmpeg, dir, dialog.FileName, new Progress<string>(s => { export.Text = s; }));
            MessageBox.Show(this, "MP4 已导出，原始 TS 分段已保留。\n\n" + dialog.FileName, "导出完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception e) { ShowError(e.Message); }
        finally { exporting = false; readingDirs.Remove(dir); export.Text = old; UpdateControls(); }
    }

    private async Task TogglePreviewAsync()
    {
        if (busy || CaptureRunning) return;
        if (previewProcess is not null) await StopPreviewAsync(); else await StartPreviewAsync();
    }

    private void RequestPauseOrResume()
    {
        if (activeDir is null || current is null || !Store.WorkerAlive(current)) return;
        try
        {
            if (current.Status == "paused") File.WriteAllText(Path.Combine(activeDir, "resume.request"), "resume");
            else if (current.Status == "recording") File.WriteAllText(Path.Combine(activeDir, "pause.request"), "pause");
            pause.Enabled = false;
        }
        catch (Exception e) { ShowError("无法发送暂停或继续请求：" + e.Message); }
    }

    private void DeleteSelected()
    {
        if (selectedDir is null) return;
        string dir = selectedDir;
        try
        {
            RecordingFiles.ValidateDelete(dir, settings.OutputRoot, IsReading(dir));
            var m = Store.Measure(dir);
            if (MessageBox.Show(this, $"将这次录像目录及其中的文件移到回收站？\n\n{dir}\n\n原始分段 {m.Count} 个，{Store.Size(m.Bytes)}。目录中的导出视频也会一同移走。", "删除录像", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            RecordingFiles.Recycle(dir, settings.OutputRoot, IsReading(dir));
            settings.RecentSessions.RemoveAll(x => x.Equals(dir, StringComparison.OrdinalIgnoreCase));
            if (activeDir == dir)
            {
                activeDir = null; current = null; Store.Write(Store.ActivePath, ""); timer.Text = "00:00:00"; saved.Text = "0 段 · 0 MB"; status.Text = "准备就绪";
                preview.SetImage(null); preview.Caption = "画面预览";
            }
            libraryDirs.RemoveAll(x => x.Equals(dir, StringComparison.OrdinalIgnoreCase));
            playerWindow?.SetPlaylist(PlayableItems());
            selectedDir = libraryDirs.FirstOrDefault(Directory.Exists); SaveSettings(); RefreshHistory(); UpdateControls(); message.Text = "录像已移到回收站。";
        }
        catch (Exception e) { ShowError("未能删除录像：" + e.Message); }
    }

    private async Task PlaySelectedAsync()
    {
        if (selectedDir is null || ffmpeg is null) return;
        string dir = selectedDir;
        await StopPreviewAsync();
        if (playerWindow is null || playerWindow.IsDisposed)
        {
            playerWindow = new PlaybackForm(PlayableItems(), PreparePlaybackAsync);
            playerWindow.StateChanged += (_, _) => { if (!IsDisposed) UpdateControls(); };
            playerWindow.FormClosed += (_, _) => { playerWindow = null; if (!IsDisposed) UpdateControls(); };
            playerWindow.Show(this);
        }
        else { playerWindow.SetPlaylist(PlayableItems()); playerWindow.Activate(); }
        await playerWindow.SelectDirectoryAsync(dir);
    }

    private async Task<PlaybackSource> PreparePlaybackAsync(string dir, CancellationToken token)
    {
        string folder = Path.Combine(Store.DataRoot, "playback", Guid.NewGuid().ToString("N"));
        string file = Path.Combine(folder, "playback.mp4"); readingDirs.Add(dir); UpdateControls();
        try { Directory.CreateDirectory(folder); await Ffmpeg.ExportAsync(ffmpeg!, dir, file, token: token); return new(file, folder); }
        catch { try { Directory.Delete(folder, true); } catch { } throw; }
        finally { readingDirs.Remove(dir); if (!IsDisposed) UpdateControls(); }
    }

    private void ShowDiagnostics()
    {
        string? dir = selectedDir ?? activeDir;
        string text = $"USB录像助手 1.2\r\nFFmpeg: {ffmpeg ?? "未找到"}\r\n数据目录: {Store.DataRoot}\r\n录像目录: {dir ?? "尚未录制"}\r\n\r\n";
        if (dir is not null) text += Store.Tail(Path.Combine(dir, "session.json")) + "\r\n\r\n" + Store.Tail(Path.Combine(dir, "ffmpeg.log"));
        else text += Store.Tail(Path.Combine(Store.DataRoot, "preview-last.log"));
        using var dialog = new Form { Text = "诊断日志", Size = new Size(840, 590), StartPosition = FormStartPosition.CenterParent, Font = Font };
        dialog.Controls.Add(new TextBox { Text = text.Replace("\r\n", "\n").Replace("\n", "\r\n"), Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 10) }); dialog.ShowDialog(this);
    }

    private void OpenDirectory(string dir)
    {
        try { Directory.CreateDirectory(dir); Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true, ArgumentList = { dir } }); } catch (Exception e) { ShowError(e.Message); }
    }
    private void ShowError(string text) => MessageBox.Show(this, text, "USB录像助手", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    private static string StatusText(string s) => s switch { "starting" => "正在启动", "recording" => "● 正在录像", "pausing" => "正在保存并暂停", "paused" => "已暂停", "stopping" => "正在保存", "finished" => "已保存", "interrupted" => "中断 · 分段已保留", "error" => "录制失败", _ => s };

    private async void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (closing) return;
        if (exporting || playerWindow?.IsPreparing == true) { e.Cancel = true; ShowError("正在准备视频，请等待完成后再关闭。"); return; }
        if (CaptureRunning && e.CloseReason == CloseReason.UserClosing)
        {
            var answer = MessageBox.Show(this, "正在录像。\n\n是：停止并保存，然后退出。\n否：只关闭界面，后台继续录像。\n取消：返回助手。\n\n后台录制时，重新打开助手即可停止。", "关闭录像助手", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (answer == DialogResult.Cancel) { e.Cancel = true; return; }
            if (answer == DialogResult.Yes)
            {
                e.Cancel = true; RequestStop(); message.Text = "停止请求已发出，正在等待最后一段保存…";
                await Task.Delay(600);
                var wait = Stopwatch.StartNew();
                while (wait.Elapsed.TotalSeconds < 13)
                {
                    current = activeDir is null ? current : Store.Read<SessionState>(Path.Combine(activeDir, "session.json"));
                    if (!Store.WorkerAlive(current) && !Store.CaptureAlive(current)) break;
                    await Task.Delay(250);
                }
                if (Store.WorkerAlive(current) || Store.CaptureAlive(current)) { ShowError("录制进程仍在保存。请稍候，或在诊断日志中检查磁盘状态。"); return; }
            }
        }
        else if (CaptureRunning && e.CloseReason is CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing) RequestStop();
        e.Cancel = true; closing = true; ticker.Stop(); await StopPreviewAsync(); SaveSettings();
        playerWindow?.Close();
        preview.SetImage(null); Close();
    }
}

internal sealed class PreviewSurface : Control
{
    private Image? image;
    private string caption = "画面预览";
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Caption { get => caption; set { caption = value; Invalidate(); } }
    public PreviewSurface() { DoubleBuffered = true; BackColor = Color.FromArgb(21, 27, 37); AccessibleName = "摄像头实时预览，点击可预览"; AccessibleRole = AccessibleRole.PushButton; Cursor = Cursors.Hand; TabStop = true; }
    public void SetImage(Image? next) { var old = image; image = next; old?.Dispose(); Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e); var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
        if (image is not null)
        {
            double factor = Math.Min((double)Width / image.Width, (double)Height / image.Height);
            int w = (int)(image.Width * factor), h = (int)(image.Height * factor); g.DrawImage(image, (Width - w) / 2, (Height - h) / 2, w, h);
            if (caption.Length > 0)
            {
                using var overlayFont = new Font("Microsoft YaHei UI", 9);
                var textSize = g.MeasureString(caption, overlayFont);
                using var shade = new SolidBrush(Color.FromArgb(205, 18, 25, 35));
                g.FillRectangle(shade, 12, 12, textSize.Width + 20, textSize.Height + 12);
                g.DrawString(caption, overlayFont, Brushes.White, 22, 18);
            }
        }
        else
        {
            int cx = Width / 2, cy = Height / 2 - 22;
            using var pen = new Pen(Color.FromArgb(118, 138, 165), 2);
            g.DrawRectangle(pen, cx - 23, cy - 14, 46, 30); g.DrawEllipse(pen, cx - 8, cy - 8, 16, 16);
            using var brush = new SolidBrush(Color.FromArgb(184, 196, 213));
            using var f = new Font("Microsoft YaHei UI", 12);
            var sf = new StringFormat { Alignment = StringAlignment.Center };
            g.DrawString(caption, f, brush, new RectangleF(0, cy + 34, Width, 32), sf);
            using var small = new Font("Microsoft YaHei UI", 9);
            g.DrawString("点击此处或「预览画面」", small, brush, new RectangleF(0, cy + 68, Width, 30), sf);
        }
    }
    protected override void Dispose(bool disposing) { if (disposing) image?.Dispose(); base.Dispose(disposing); }
}
