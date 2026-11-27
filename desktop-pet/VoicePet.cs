using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

internal static class VoicePet
{
    [STAThread]
    private static int Main(string[] args)
    {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }
        catch (EntryPointNotFoundException) { SetProcessDPIAware(); }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (args.Length == 3 && args[0] == "--self-test")
        {
            try
            {
                using (var pet = new PetWindow(args[1], registerTray: false))
                    pet.VerifyControls(args[2]);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        var directory = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".."));
        using (var mutex = new Mutex(false, @"Local\CodexSessionVoicePet"))
        using (var activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CodexSessionVoicePetActivate"))
        using (var shutdown = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CodexSessionVoicePetExit"))
        {
            if (args.Length == 1 && args[0] == "--exit")
            {
                shutdown.Set();
                return 0;
            }
            bool owned;
            try { owned = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { owned = true; }
            if (!owned)
            {
                activate.Set();
                return 0;
            }
            try
            {
                StartVoiceWorker(directory);
                using (var pet = new PetWindow(Path.Combine(directory, "volume.txt"), activate, shutdown))
                    Application.Run(pet);
            }
            finally { mutex.ReleaseMutex(); }
        }
        return 0;
    }

    internal static Process RunNotifier(string directory, string argument)
    {
        string node = "node.exe";
        string nodeSetting = Path.Combine(directory, "node-path.txt");
        if (File.Exists(nodeSetting))
        {
            string configured = File.ReadAllText(nodeSetting).Trim();
            if (File.Exists(configured)) node = configured;
        }
        string notifier = Path.Combine(directory, "notify.cjs");
        return Process.Start(new ProcessStartInfo(node, "\"" + notifier + "\" " + argument) {
            UseShellExecute = false, CreateNoWindow = true
        });
    }

    private static void StartVoiceWorker(string directory)
    {
        if (!File.Exists(Path.Combine(directory, "notify.cjs"))) return;
        try { using (RunNotifier(directory, "--start-worker")) { } }
        catch (System.ComponentModel.Win32Exception) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
}

internal sealed class VoiceVolume
{
    public const int Maximum = 200;
    private readonly string path;

    public VoiceVolume(string path) { this.path = path; }

    public int Read()
    {
        string text;
        try { text = File.ReadAllText(path).Trim(); }
        catch (FileNotFoundException) { return 100; }
        catch (DirectoryNotFoundException) { return 100; }
        int value;
        return text.Length <= 3 && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value >= 0 && value <= Maximum ? value : 100;
    }

    public void Write(int volume)
    {
        WriteSetting(path, volume.ToString(CultureInfo.InvariantCulture));
    }

    internal static void WriteSetting(string path, string value)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path), ".pet-setting-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, value + "\n", new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }
}

internal sealed class PetWindow : Form
{
    private const string AppDisplayName = "SessionBell";
    private const int BarWidth = 180;
    private const int BarHeight = 40;
    private const int BackgroundInset = 3;
    private const int DefaultOpacity = 80;
    private const string LevelHint = "按住后左右拖动";
    private readonly VoiceVolume store;
    private readonly VolumeSlider slider;
    private readonly Panel volumeStrip;
    private readonly VolumeKey level;
    private readonly VolumeButton mute;
    private readonly SessionTitleLabel status;
    private readonly PetButton replay;
    private readonly PetFace face;
    private readonly ToolTip hints;
    private readonly NotifyIcon tray;
    private readonly Icon trayImage;
    private readonly ContextMenuStrip widgetMenu;
    private readonly ContextMenuStrip trayMenu;
    private bool trayDisposed;
    private readonly System.Windows.Forms.Timer saveTimer;
    private readonly string voiceDirectory;
    private readonly string opacityPath;
    private readonly string lastAnnouncement;
    private readonly string playingTitlePath;
    private readonly string unreadTitlePath;
    private Process replayProcess;
    private string playingTitle;
    private string unreadTitle;
    private string DisplayedTitle { get { return playingTitle ?? unreadTitle; } }
    private string pauseEventName;
    private int dpi = 96;
    private Font titleFont;
    private Font hanTitleFont;
    private Font valueFont;
    private bool legacyEdges;
    private bool framePending;
    private bool renderingFrame;
    private int previousVolume = 70;
    private int stripStartVolume;
    private int windowOpacity = DefaultOpacity;
    private bool precisionOpen;
    private bool volumePointerWasInside;

    public PetWindow(string path, EventWaitHandle activate = null, EventWaitHandle shutdown = null, bool registerTray = true)
    {
        store = new VoiceVolume(path);
        voiceDirectory = Path.GetDirectoryName(path);
        opacityPath = Path.Combine(voiceDirectory, "opacity.txt");
        windowOpacity = ReadOpacity();
        lastAnnouncement = Path.Combine(voiceDirectory, "last-announcement.wav");
        playingTitlePath = Path.Combine(voiceDirectory, "playing-title.txt");
        unreadTitlePath = Path.Combine(voiceDirectory, "unread-title.txt");
        Text = AppDisplayName;
        Font = new Font("Microsoft YaHei UI", 9F);
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        BackColor = PetTheme.Surface;
        ClientSize = new Size(BarWidth, BarHeight);
        StartPosition = FormStartPosition.Manual;
        Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.Right - Width - 20, area.Bottom - Height - 20);
        TopMost = true;
        ShowIcon = false;
        ShowInTaskbar = false;

        face = new PetFace { AccessibleName = AppDisplayName };
        status = new SessionTitleLabel { Text = AppDisplayName, ForeColor = PetTheme.Text };
        slider = new VolumeSlider { AccessibleName = "播报音量", BackColor = PetTheme.Surface };
        mute = new VolumeButton { ForeColor = PetTheme.Accent, BackColor = PetTheme.Surface, Cursor = Cursors.Hand };
        volumeStrip = new Panel { Visible = false, BackColor = PetTheme.Surface };
        volumeStrip.Controls.AddRange(new Control[] { slider, mute });
        slider.Invalidated += delegate { QueueFrame(); };
        mute.Invalidated += delegate { QueueFrame(); };
        foreach (Control control in new Control[] { this, volumeStrip, slider, mute })
            control.MouseLeave += delegate { CheckVolumePointer(Cursor.Position); };
        level = new VolumeKey { TabIndex = 1 };
        replay = new PetButton(PetAction.Replay, "重放上一条播报") { TabIndex = 2 };
        replay.Click += delegate {
            if (replay.Action == PetAction.Replay) ReplayLast();
            else TogglePause();
        };
        hints = new ToolTip();
        hints.SetToolTip(slider, "播报音量");
        hints.SetToolTip(level, LevelHint);
        level.Click += delegate { ToggleMute(); };
        level.AdjustmentChanged += delegate {
            if (level.IsAdjusting)
            {
                stripStartVolume = slider.Value;
                ShowVolumeStrip();
            }
            else if (precisionOpen) slider.Focus();
        };
        level.TrackMoved += distance => {
            if (precisionOpen) slider.Value = stripStartVolume + slider.ValueDelta(distance);
        };
        level.PrecisionRequested += delegate {
            if (!Visible) return;
            ShowVolumeStrip();
            slider.Focus();
        };
        Deactivate += delegate { if (precisionOpen) CloseVolumeStrip(); };
        level.PreviewKeyDown += delegate(object sender, PreviewKeyDownEventArgs e) {
            if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down) e.IsInputKey = true;
        };
        level.KeyDown += delegate(object sender, KeyEventArgs e) {
            if (e.KeyCode != Keys.Up && e.KeyCode != Keys.Down) return;
            slider.Value += e.KeyCode == Keys.Up ? 5 : -5;
            e.Handled = true;
        };
        hints.SetToolTip(replay, "重放上一条播报");

        widgetMenu = CreateMenu();
        widgetMenu.Opened += delegate { widgetMenu.Location = PopupLocation(widgetMenu.Size); };
        ContextMenuStrip = widgetMenu;
        Controls.AddRange(new Control[] { face, status, level, replay });
        foreach (Control control in Controls)
        {
            control.ContextMenuStrip = widgetMenu;
            control.Invalidated += delegate { QueueFrame(); };
            control.GotFocus += delegate { QueueFrame(); };
            control.LostFocus += delegate { QueueFrame(); };
        }
        Controls.Add(volumeStrip);
        foreach (Control handle in new Control[] { this, face, status }) handle.MouseDown += BeginDrag;

        try { slider.Value = store.Read(); }
        catch (IOException) { slider.Value = 100; hints.SetToolTip(level, "读取播报音量失败"); }
        catch (UnauthorizedAccessException) { slider.Value = 100; hints.SetToolTip(level, "读取播报音量失败"); }
        if (slider.Value > 0) previousVolume = slider.Value;
        UpdateLevel();

        saveTimer = new System.Windows.Forms.Timer { Interval = 50 };
        saveTimer.Tick += delegate { SaveLevel(); };
        slider.ValueChanged += delegate {
            if (slider.Value > 0) previousVolume = slider.Value;
            UpdateLevel();
            if (!saveTimer.Enabled) saveTimer.Start();
        };
        mute.Click += delegate { ToggleMute(); };
        FormClosing += delegate {
            if (saveTimer.Enabled) SaveLevel();
            EventWaitHandle signal;
            if (TryOpenPause(out signal))
                using (signal) signal.Reset();
        };
        var opacityRefresh = Stopwatch.StartNew();
        var refresh = new System.Windows.Forms.Timer { Interval = 250 };
        refresh.Tick += delegate {
            if (shutdown != null && shutdown.WaitOne(0)) { Close(); return; }
            RefreshReplay();
            RefreshPlayingTitle();
            if (Visible)
            {
                Point pointer = Cursor.Position;
                CheckVolumePointer(pointer);
                level.RefreshHover(pointer);
                replay.RefreshHover(pointer);
            }
            if (opacityRefresh.ElapsedMilliseconds >= 1000)
            {
                opacityRefresh.Restart();
                RefreshOpacity();
            }
            if (activate != null && activate.WaitOne(0)) ShowWidget();
        };
        FormClosed += delegate {
            saveTimer.Dispose();
            refresh.Dispose();
            hints.Dispose();
            if (titleFont != null) titleFont.Dispose();
            if (hanTitleFont != null) hanTitleFont.Dispose();
            if (valueFont != null) valueFont.Dispose();
            if (replayProcess != null) replayProcess.Dispose();
        };
        refresh.Start();

        if (registerTray)
        {
            trayImage = CreateTrayIcon();
            trayMenu = CreateMenu();
            tray = new NotifyIcon { Text = AppDisplayName, Icon = trayImage, ContextMenuStrip = trayMenu };
            tray.MouseClick += delegate(object sender, MouseEventArgs e) {
                if (e.Button != MouseButtons.Left) return;
                if (Visible) Hide(); else ShowWidget();
            };
            tray.Visible = true;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !trayDisposed)
        {
            trayDisposed = true;
            if (tray != null)
            {
                tray.Visible = false;
                tray.Dispose();
            }
            if (widgetMenu != null) widgetMenu.Dispose();
            if (trayMenu != null) trayMenu.Dispose();
            if (trayImage != null) trayImage.Dispose();
        }
        base.Dispose(disposing);
    }

    private int ReadOpacity()
    {
        try
        {
            int value;
            string text = File.ReadAllText(opacityPath).Trim();
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
                && value >= 1 && value <= 100 ? value : DefaultOpacity;
        }
        catch (FileNotFoundException) { return DefaultOpacity; }
        catch (IOException) { return windowOpacity; }
        catch (UnauthorizedAccessException) { return windowOpacity; }
    }

    private void RefreshOpacity()
    {
        int value = ReadOpacity();
        if (value == windowOpacity) return;
        windowOpacity = value;
        if (legacyEdges) Opacity = windowOpacity / 100.0;
        else QueueFrame();
    }

    private void ShowVolumeStrip()
    {
        volumePointerWasInside = Bounds.Contains(Cursor.Position);
        precisionOpen = true;
        hints.Hide(level);
        volumeStrip.BringToFront();
        volumeStrip.Show();
        QueueFrame();
    }

    private void CloseVolumeStrip()
    {
        precisionOpen = false;
        volumePointerWasInside = false;
        if (volumeStrip == null || volumeStrip.IsDisposed) return;
        bool restoreFocus = volumeStrip.ContainsFocus && Visible;
        volumeStrip.Hide();
        if (restoreFocus) level.Focus();
        QueueFrame();
    }

    private void CheckVolumePointer(Point pointer)
    {
        if (!precisionOpen) return;
        if (Bounds.Contains(pointer)) volumePointerWasInside = true;
        else if (volumePointerWasInside && !level.IsAdjusting && !slider.Capture) CloseVolumeStrip();
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (precisionOpen && keyData == Keys.Escape)
        {
            CloseVolumeStrip();
            return true;
        }
        return base.ProcessCmdKey(ref message, keyData);
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        PositionPopups();
    }

    private void PositionPopups()
    {
        if (widgetMenu != null && widgetMenu.Visible)
            widgetMenu.Location = PopupLocation(widgetMenu.Size);
    }

    private ContextMenuStrip CreateMenu()
    {
        var menu = new ContextMenuStrip();
        var hideItem = menu.Items.Add("收起到系统托盘");
        hideItem.Name = "hideToTray";
        hideItem.Click += delegate { Hide(); };
        var showItem = menu.Items.Add("显示 SessionBell");
        showItem.Click += delegate { ShowWidget(); };
        var readStop = new ToolStripMenuItem("已读后怎么处理") { Name = "readStop" };
        foreach (var choice in new[] {
            new ToolStripMenuItem("立即停止") { Tag = "0" },
            new ToolStripMenuItem("500 毫秒淡出") { Tag = "500" },
            new ToolStripMenuItem("1 秒淡出") { Tag = "1000" },
            new ToolStripMenuItem("继续播完") { Tag = "continue" },
        })
        {
            choice.Click += delegate {
                try { VoiceVolume.WriteSetting(Path.Combine(voiceDirectory, "read-stop.txt"), (string)choice.Tag); }
                catch (IOException) { ShowReadStopError(); }
                catch (UnauthorizedAccessException) { ShowReadStopError(); }
            };
            readStop.DropDownItems.Add(choice);
        }
        menu.Items.Add(readStop);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出 SessionBell").Click += delegate { Close(); };
        menu.Opening += delegate {
            CloseVolumeStrip();
            hideItem.Visible = Visible;
            showItem.Visible = !Visible;
            string current = ReadStopSelection();
            foreach (ToolStripMenuItem item in readStop.DropDownItems)
                item.Checked = (string)item.Tag == current;
        };
        return menu;
    }

    private string ReadStopSelection()
    {
        string setting = ReadSetting("read-stop.txt");
        if (setting == "0" || setting == "500" || setting == "1000" || setting == "continue") return setting;
        return ReadSetting("stop-on-read.txt") == "0" ? "continue" : "500";
    }

    private string ReadSetting(string file)
    {
        try { return File.ReadAllText(Path.Combine(voiceDirectory, file)).Trim(); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private void ShowReadStopError()
    {
        MessageBox.Show(this, "无法保存已读后的播报设置。", AppDisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private Point PopupLocation(Size size)
    {
        Rectangle area = Screen.FromControl(this).WorkingArea;
        int gap = Px(4);
        int preferred = area.Bottom - Bottom >= Top - area.Top ? Bottom + gap : Top - gap - size.Height;
        int lastTop = Math.Max(area.Top, area.Bottom - size.Height);

        return new Point(
            Math.Max(area.Left, Math.Min(area.Right, Right) - size.Width),
            Math.Max(area.Top, Math.Min(lastTop, preferred)));
    }

    private void ShowWidget()
    {
        if (!Visible) Show();
        WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
        QueueFrame();
    }

    private static Icon CreateTrayIcon()
    {
        using (var bitmap = new Bitmap(48, 48))
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Transparent);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.ScaleTransform(48 / 22F, 48 / 22F);
            PetFace.DrawWave(graphics, false);
            var handle = bitmap.GetHicon();
            try
            {
                using (var icon = Icon.FromHandle(handle)) return (Icon)icon.Clone();
            }
            finally { DestroyIcon(handle); }
        }
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);

    private void UpdateLevel()
    {
        mute.Text = slider.Value + "%";
        mute.ForeColor = slider.Value == 0 ? PetTheme.Secondary : PetTheme.Text;
        mute.AccessibleName = slider.Value == 0 ? "恢复播报" : "播报音量 " + mute.Text + "，点击静音";
        hints.SetToolTip(mute, slider.Value == 0 ? "点击恢复播报" : "点击静音");
        level.Muted = slider.Value == 0;
        level.AccessibleName = "调节播报音量 " + mute.Text;
        level.Invalidate();
        face.Muted = slider.Value == 0;
        face.Invalidate();
        RefreshReplay();
    }

    private void ToggleMute()
    {
        slider.Value = slider.Value == 0 ? previousVolume : 0;
        SaveLevel();
    }

    private bool SaveLevel()
    {
        saveTimer.Stop();
        try
        {
            store.Write(slider.Value);
            hints.SetToolTip(level, LevelHint);
            return true;
        }
        catch (IOException) { hints.SetToolTip(level, "保存播报音量失败"); }
        catch (UnauthorizedAccessException) { hints.SetToolTip(level, "保存播报音量失败"); }
        return false;
    }

    private void ReplayLast()
    {
        if (replayProcess != null || slider.Value == 0 || !File.Exists(lastAnnouncement)) return;
        if (saveTimer.Enabled && !SaveLevel()) return;

        try
        {
            replayProcess = VoicePet.RunNotifier(voiceDirectory, "--replay");
            RefreshReplay();
        }
        catch (System.ComponentModel.Win32Exception) { ShowReplayError(); }
        catch (IOException) { ShowReplayError(); }
    }

    private void RefreshReplay()
    {
        if (replayProcess != null && replayProcess.HasExited)
        {
            bool played = replayProcess.ExitCode == 0;
            replayProcess.Dispose();
            replayProcess = null;
            if (!played) ShowReplayError();
        }
        RefreshPlaybackAvailability();
    }

    private void RefreshPlaybackAvailability()
    {
        replay.Enabled = replay.Action != PetAction.Replay || (replayProcess == null && slider.Value > 0 && File.Exists(lastAnnouncement));
    }

    private void ShowReplayError()
    {
        if (Visible) hints.Show("重放失败", replay, replay.Width / 2, 0, 2500);
    }

    private string ReadPlayingTitle(out string eventName)
    {
        eventName = null;
        if (!File.Exists(playingTitlePath)) return null;
        try
        {
            using (var stream = new FileStream(playingTitlePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
            {
                int processId;
                if (!int.TryParse(reader.ReadLine(), out processId) || processId < 1) return null;
                string title = reader.ReadLine();
                if (string.IsNullOrWhiteSpace(title)) return null;
                using (var player = Process.GetProcessById(processId))
                    if (player.HasExited) return null;
                const string prefix = @"Local\SessionBellPause-";
                string candidate = reader.ReadLine();
                Guid id;
                if (candidate != null && candidate.StartsWith(prefix, StringComparison.Ordinal)
                    && Guid.TryParseExact(candidate.Substring(prefix.Length), "N", out id))
                    eventName = candidate;
                return title;
            }
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private void RefreshPlayingTitle()
    {
        string previousTitle = DisplayedTitle;
        playingTitle = ReadPlayingTitle(out pauseEventName);
        unreadTitle = ReadUnreadTitle();
        bool changed = DisplayedTitle != previousTitle;
        EventWaitHandle signal;
        bool canPause = TryOpenPause(out signal);
        using (signal)
            UpdatePlaybackButton(!canPause ? PetAction.Replay : signal.WaitOne(0) ? PetAction.Resume : PetAction.Pause);
        if (changed) RefreshTitleLabel();
    }

    private string ReadUnreadTitle()
    {
        try
        {
            using (var stream = new FileStream(unreadTitlePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
            {
                string title = reader.ReadLine();
                return string.IsNullOrWhiteSpace(title) ? null : title;
            }
        }
        catch (FileNotFoundException) { return null; }
        catch (IOException) { return unreadTitle; }
        catch (UnauthorizedAccessException) { return unreadTitle; }
    }

    private bool TryOpenPause(out EventWaitHandle signal)
    {
        signal = null;
        return pauseEventName != null && EventWaitHandle.TryOpenExisting(pauseEventName, out signal);
    }

    private void TogglePause()
    {
        EventWaitHandle signal;
        if (!TryOpenPause(out signal)) return;
        using (signal)
        {
            bool paused = !signal.WaitOne(0);
            if (paused) signal.Set();
            else signal.Reset();
            UpdatePlaybackButton(paused ? PetAction.Resume : PetAction.Pause);
        }
    }

    private void UpdatePlaybackButton(PetAction action)
    {
        if (replay.Action == action) return;
        replay.Action = action;
        replay.AccessibleName = action == PetAction.Pause ? "暂停播报" :
            action == PetAction.Resume ? "继续播报" : "重放上一条播报";
        hints.SetToolTip(replay, replay.AccessibleName);
        RefreshPlaybackAvailability();
        replay.Invalidate();
    }

    private int Px(int unit) { return (unit * dpi + 48) / 96; }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.FromControl(this).WorkingArea;
        int displayDpi = 96;
        try { displayDpi = (int)GetDpiForWindow(Handle); }
        catch (EntryPointNotFoundException) { using (var graphics = CreateGraphics()) displayDpi = (int)graphics.DpiX; }
        ApplyLayout(displayDpi);
        Location = new Point(area.Right - Width - Px(14), area.Bottom - Height - Px(14));
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x02E0 && status != null)
        {
            var proposed = (NativeRect)Marshal.PtrToStructure(message.LParam, typeof(NativeRect));
            ApplyLayout((int)(message.WParam.ToInt64() & 0xFFFF));
            Location = new Point(proposed.Left, proposed.Top);
            return;
        }
        base.WndProc(ref message);
    }

    private static bool HasHan(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (int index = 0; index < text.Length; index++)
        {
            int code = text[index];
            if (char.IsSurrogatePair(text, index)) code = char.ConvertToUtf32(text, index++);
            if ((code >= 0x3400 && code <= 0x9FFF) || (code >= 0xF900 && code <= 0xFAFF)
                || (code >= 0x20000 && code <= 0x2FA1F) || (code >= 0x30000 && code <= 0x323AF))
                return true;
        }
        return false;
    }

    private void ApplyLayout(int displayDpi)
    {
        Font oldTitle = null, oldHanTitle = null;
        if (titleFont == null || displayDpi != dpi)
        {
            dpi = displayDpi > 0 ? displayDpi : 96;
            oldTitle = titleFont;
            oldHanTitle = hanTitleFont;
            var oldValue = valueFont;
            titleFont = new Font(SystemFonts.MessageBoxFont.FontFamily, Px(13), FontStyle.Regular, GraphicsUnit.Pixel);
            hanTitleFont = new Font("Microsoft YaHei UI", Px(13), FontStyle.Regular, GraphicsUnit.Pixel);
            if (!string.Equals(hanTitleFont.Name, "Microsoft YaHei UI", StringComparison.OrdinalIgnoreCase))
            {
                hanTitleFont.Dispose();
                hanTitleFont = (Font)titleFont.Clone();
            }
            valueFont = new Font("Segoe UI Semibold", Px(13), FontStyle.Regular, GraphicsUnit.Pixel);
            mute.Font = valueFont;
            if (oldValue != null) oldValue.Dispose();
        }
        SuspendLayout();
        face.Bounds = new Rectangle(Px(9), Px(9), Px(22), Px(22));
        level.Bounds = new Rectangle(Px(115), Px(5), Px(28), Px(30));
        int titleLeft = Px(37);
        status.Bounds = new Rectangle(titleLeft, level.Top, level.Left - titleLeft, level.Height);
        replay.Bounds = new Rectangle(Px(145), Px(5), Px(23), Px(30));
        ClientSize = new Size(Px(BarWidth), Px(BarHeight));
        volumeStrip.Bounds = new Rectangle(Px(9), Px(3), ClientSize.Width - Px(18), ClientSize.Height - Px(6));
        mute.Bounds = new Rectangle(volumeStrip.Width - Px(46), 0, Px(46), volumeStrip.Height);
        slider.Bounds = new Rectangle(0, 0, mute.Left, volumeStrip.Height);
        ResumeLayout();
        RefreshTitleLabel();
        PositionPopups();
        if (oldTitle != null) oldTitle.Dispose();
        if (oldHanTitle != null) oldHanTitle.Dispose();
    }

    private void RefreshTitleLabel()
    {
        string title = DisplayedTitle;
        status.Text = title ?? AppDisplayName;
        status.Font = HasHan(title) ? hanTitleFont : titleFont;
        hints.SetToolTip(status, title);
        QueueFrame();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);

    private void BeginDrag(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        ReleaseCapture();
        SendMessage(Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
    }

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam);

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        DrawOutline(e.Graphics);
    }

    private void DrawOutline(Graphics graphics)
    {
        Rectangle bounds = BackgroundBounds;
        if (bounds.Width <= 1 || bounds.Height <= 1) return;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var border = PetTheme.Round(new RectangleF(bounds.Left + .5F, bounds.Top + .5F,
            bounds.Width - 1, bounds.Height - 1), bounds.Height / 2F))
        using (var outline = new Pen(PetTheme.Border))
            graphics.DrawPath(outline, border);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (legacyEdges) SetLegacyRegion();
        QueueFrame();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var options = base.CreateParams;
            options.ExStyle |= 0x80000;
            return options;
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible) CloseVolumeStrip();
        QueueFrame();
    }

    private void QueueFrame()
    {
        if (legacyEdges || renderingFrame || framePending || !IsHandleCreated || !Visible || IsDisposed) return;
        framePending = true;
        BeginInvoke((MethodInvoker)delegate {
            framePending = false;
            RenderFrame();
        });
    }

    private void RenderFrame()
    {
        if (legacyEdges || renderingFrame || !Visible || IsDisposed || Width < 1 || Height < 1) return;
        renderingFrame = true;
        try
        {
            using (var frame = new Bitmap(Width, Height, PixelFormat.Format32bppArgb))
            {
                DrawWidgetFrame(frame);
                if (RoundedSurface.Present(Handle, frame, BackgroundBounds,
                    (byte)Math.Round(byte.MaxValue * (windowOpacity / 100.0)))) return;
            }
            legacyEdges = true;
            Opacity = windowOpacity / 100.0;
            SetLegacyRegion();
            Invalidate(true);
        }
        finally { renderingFrame = false; }
    }

    private void DrawWidgetFrame(Bitmap frame)
    {
        if (!volumeStrip.Visible)
        {
            DrawToBitmap(frame, ClientRectangle);
            // Extend the drawing into the space before the shifted volume icon without changing hit targets.
            var textBounds = Rectangle.FromLTRB(status.Left, status.Top,
                status.Right + Px(PetButton.IconOffset), status.Bottom);
            using (var graphics = Graphics.FromImage(frame))
            using (var background = new SolidBrush(PetTheme.Surface))
            {
                graphics.FillRectangle(background, level.Bounds);
                graphics.FillRectangle(background, replay.Bounds);
                graphics.FillRectangle(background, textBounds);
                status.DrawTitle(graphics, textBounds);
                // Draw the buttons on the frame so their graphics aren't clipped to their hit rectangles.
                level.DrawGlyph(graphics, level.Bounds, 4);
                replay.DrawGlyph(graphics, replay.Bounds, 0);
            }
            return;
        }
        using (var graphics = Graphics.FromImage(frame))
        {
            graphics.Clear(PetTheme.Surface);
        }
        // The volume button stays alive to retain mouse capture during the drag.
        volumeStrip.DrawToBitmap(frame, volumeStrip.Bounds);
        using (var graphics = Graphics.FromImage(frame)) DrawOutline(graphics);
    }

    private Rectangle BackgroundBounds { get { return Rectangle.Inflate(ClientRectangle, -Px(BackgroundInset), -Px(BackgroundInset)); } }

    private void SetLegacyRegion()
    {
        if (Width <= 0 || Height <= 0) return;
        using (var shape = PetTheme.Round(new RectangleF(0, 0, Width, Height), Height / 2F))
        {
            var previous = Region;
            Region = new Region(shape);
            if (previous != null) previous.Dispose();
        }
    }

    private void VerifyMenuPlacements()
    {
        var area = Screen.FromControl(this).WorkingArea;
        var original = Location;
        foreach (bool opensDown in new[] { true, false })
        {
            Location = new Point(area.Right - Width - Px(4), opensDown ? area.Top : area.Bottom - Height);
            // Exercise both a screen-coordinate invocation and a child-control invocation.
            if (opensDown) widgetMenu.Show(PointToScreen(Point.Empty));
            else widgetMenu.Show(level, Point.Empty);
            if (!widgetMenu.Visible) throw new InvalidOperationException("The widget menu did not open.");
            VerifyPopupPlacement(widgetMenu.Bounds, area, opensDown, "context menu");
            widgetMenu.Close();
        }
        Location = original;
    }

    private void VerifyPopupPlacement(Rectangle popup, Rectangle area, bool opensDown, string name)
    {
        int gap = Px(4);
        if (!(opensDown ? popup.Top == Bottom + gap : popup.Bottom == Top - gap) || !area.Contains(popup))
            throw new InvalidOperationException("Unexpected " + name + " popup position: " + popup);
    }

    private void VerifyTitleRendering(string screenshot)
    {
        using (var image = new Bitmap(Width, Height))
        {
            DrawWidgetFrame(image);
            var background = BackgroundBounds;
            using (var preview = new Bitmap(background.Width, background.Height))
            using (var shape = PetTheme.Round(new RectangleF(0, 0, background.Width, background.Height), background.Height / 2F))
            using (var graphics = Graphics.FromImage(preview))
            {
                graphics.SetClip(shape);
                graphics.DrawImageUnscaled(image, -background.Left, -background.Top);
                preview.Save(screenshot, System.Drawing.Imaging.ImageFormat.Png);
            }
            int first = status.Bottom;
            int last = status.Top - 1;
            for (int y = status.Top; y < status.Bottom; y++)
            {
                for (int x = status.Left; x < status.Right; x++)
                {
                    Color pixel = image.GetPixel(x, y);
                    if (pixel.R < 150 || pixel.G < 150 || pixel.B < 150) continue;
                    first = Math.Min(first, y);
                    last = y;
                    break;
                }
            }
            double inkCenter = (first + last) / 2.0;
            if (first > last || last - first + 1 > Px(17) || Math.Abs(inkCenter - Height / 2.0) > Px(3))
                throw new InvalidOperationException("The long title was not drawn as one centered line.");
        }
    }

    private void VerifyMarginGeometry()
    {
        Rectangle background = BackgroundBounds;
        if (ClientSize != new Size(Px(BarWidth), Px(BarHeight)) ||
            background != Rectangle.Inflate(ClientRectangle, -Px(3), -Px(3)) ||
            face.Bounds != new Rectangle(Px(9), Px(9), Px(22), Px(22)) ||
            status.Bounds != new Rectangle(Px(37), Px(5), Px(115) - Px(37), Px(30)) ||
            level.Bounds != new Rectangle(Px(115), Px(5), Px(28), Px(30)) ||
            replay.Bounds != new Rectangle(Px(145), Px(5), Px(23), Px(30)))
            throw new InvalidOperationException("Reducing the margin moved or resized an original control.");
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
                if ((RoundedSurface.SurfaceAlpha(background, ClientRectangle, x, y, 2) != 0) !=
                    (RoundedSurface.PillAlpha(ClientRectangle, x, y) != 0))
                    throw new InvalidOperationException("The original widget hit area changed.");
    }

    public void VerifyControls(string screenshot)
    {
        if (tray != null) throw new InvalidOperationException("The self-test created a system tray icon.");
        if (slider.Value != 64) throw new InvalidOperationException("Could not read starting volume.");
        Show();
        VerifyMarginGeometry();
        if (hints.GetToolTip(level) != "按住后左右拖动")
            throw new InvalidOperationException("The volume button should show the short drag hint.");
        var choices = ((ToolStripMenuItem)widgetMenu.Items["readStop"]).DropDownItems;
        if (choices.Count != 4 || ReadStopSelection() != "500")
            throw new InvalidOperationException("The read-stop menu did not have the four modes with a 500 ms default.");
        foreach (ToolStripMenuItem choice in choices)
        {
            choice.PerformClick();
            if (ReadStopSelection() != (string)choice.Tag)
                throw new InvalidOperationException("The selected read-stop mode was not saved.");
        }
        if (replay.Enabled) throw new InvalidOperationException("Replay should require cached audio.");
        File.WriteAllBytes(lastAnnouncement, new byte[] { 1 });
        RefreshReplay();
        if (!replay.Enabled) throw new InvalidOperationException("Replay did not detect cached audio.");
        slider.Value = 165;
        SaveLevel();
        if (store.Read() != 165 || mute.Text != "165%") throw new InvalidOperationException("Slider did not save.");
        var center = new Point(level.Width / 2, level.Height / 2);
        level.BeginGesture(center);
        level.EndGesture(true);
        if (store.Read() != 0 || mute.Text != "0%" || !level.Muted || replay.Enabled) throw new InvalidOperationException("Mute did not save.");
        level.PerformClick();
        if (store.Read() != 165 || level.Muted) throw new InvalidOperationException("Unmute did not restore volume.");
        Rectangle fixedBounds = Bounds;
        level.BeginGesture(center);
        var waiting = Stopwatch.StartNew();
        while (!level.IsAdjusting && waiting.ElapsedMilliseconds < 1000)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        if (!volumeStrip.Visible || !precisionOpen || Bounds != fixedBounds || slider.Value != 165
            || GetChildAtPoint(status.Location) != volumeStrip)
            throw new InvalidOperationException("Holding the volume button did not turn the main bar into a slider.");
        var inside = new Point(fixedBounds.Left + fixedBounds.Width / 2, fixedBounds.Top + fixedBounds.Height / 2);
        var outside = new Point(fixedBounds.Left - 1, inside.Y);
        CheckVolumePointer(inside);
        CheckVolumePointer(outside);
        if (!precisionOpen) throw new InvalidOperationException("Leaving the bar interrupted a held volume gesture.");
        level.UpdateGesture(new Point(center.X + Px(12), center.Y));
        if (slider.Value <= 165 || mute.Text != slider.Value + "%")
            throw new InvalidOperationException("Rightward drag did not raise volume on the main bar.");
        level.UpdateGesture(new Point(center.X - Px(12), center.Y));
        int draggedValue = slider.Value;
        if (draggedValue >= 165) throw new InvalidOperationException("Leftward drag did not reduce volume.");
        level.EndGesture(true);
        if (level.IsAdjusting || !volumeStrip.Visible || !precisionOpen || slider.Value != draggedValue || Bounds != fixedBounds)
            throw new InvalidOperationException("Releasing a hold gesture closed the volume adjustment mode.");
        var escape = Message.Create(Handle, 0x0100, new IntPtr((int)Keys.Escape), IntPtr.Zero);
        if (!ProcessCmdKey(ref escape, Keys.Escape) || slider.Visible || Bounds != fixedBounds)
            throw new InvalidOperationException("Escape did not restore the main bar after a hold gesture.");
        slider.Value = 165;
        SaveLevel();
        int idleWidth = ClientSize.Width;
        if (status.Text != AppDisplayName || slider.Visible || idleWidth != Px(BarWidth))
            throw new InvalidOperationException("The idle widget did not show its name in the fixed-width row.");
        SendMessage(level.Handle, 0x007B, level.Handle, new IntPtr(-1));
        if (!precisionOpen || !slider.Visible || Bounds != fixedBounds ||
            !Bounds.Contains(slider.RectangleToScreen(slider.ClientRectangle)) || slider.Right > mute.Left)
            throw new InvalidOperationException("The precision slider did not open inside the main bar.");
        if (TextRenderer.MeasureText("200%", mute.Font, Size.Empty, TextFormatFlags.NoPadding).Width > mute.ClientSize.Width)
            throw new InvalidOperationException("The maximum volume label does not fit in the main bar.");
        int previousValue = slider.Value;
        slider.Value = slider.ValueAt(Point.Empty);
        if (slider.Value != 0) throw new InvalidOperationException("The left end of the track was not zero volume.");
        slider.Value = slider.ValueAt(new Point(slider.Width, 0));
        if (slider.Value != VoiceVolume.Maximum) throw new InvalidOperationException("The right end of the track was not maximum volume.");
        slider.Value = slider.ValueAt(new Point(slider.Width / 2, 0));
        if (Math.Abs(slider.Value - VoiceVolume.Maximum / 2) > 2)
            throw new InvalidOperationException("The midpoint of the track was not half volume.");
        slider.Value = previousValue;
        SaveLevel();
        if (!ProcessCmdKey(ref escape, Keys.Escape) || slider.Visible || Bounds != fixedBounds)
            throw new InvalidOperationException("Escape did not restore the main bar.");
        SendMessage(level.Handle, 0x007B, level.Handle, new IntPtr(-1));
        foreach (int target in new[] { slider.Width / 3, slider.Width * 2 / 3 })
        {
            slider.Value = slider.ValueAt(new Point(target, 0));
            SendMessage(slider.Handle, 0x0202, IntPtr.Zero, IntPtr.Zero);
            if (!slider.Visible || !precisionOpen || Bounds != fixedBounds || mute.Text != slider.Value + "%")
                throw new InvalidOperationException("Releasing the slider interrupted repeated precision adjustments.");
        }
        int precisionVolume = slider.Value;
        mute.PerformClick();
        if (!precisionOpen || slider.Value != 0)
            throw new InvalidOperationException("Toggling mute closed precision adjustment.");
        mute.PerformClick();
        if (!precisionOpen || slider.Value != precisionVolume)
            throw new InvalidOperationException("Unmute did not restore the precision level.");
        if (!ProcessCmdKey(ref escape, Keys.Escape) || slider.Visible || Bounds != fixedBounds)
            throw new InvalidOperationException("Escape did not end repeated precision adjustment.");
        SendMessage(level.Handle, 0x007B, level.Handle, new IntPtr(-1));
        CheckVolumePointer(inside);
        if (!precisionOpen) throw new InvalidOperationException("Moving inside the bar closed the volume mode.");
        CheckVolumePointer(outside);
        if (precisionOpen || slider.Visible || Bounds != fixedBounds)
            throw new InvalidOperationException("Moving outside the bar did not close the volume mode.");
        VerifyMenuPlacements();
        Rectangle idleBounds = Bounds;
        Rectangle volumeButton = level.RectangleToScreen(level.ClientRectangle);
        Rectangle replayButton = replay.RectangleToScreen(replay.ClientRectangle);
        using (var current = Process.GetCurrentProcess())
            File.WriteAllText(playingTitlePath, current.Id + "\n6轴台");
        RefreshPlayingTitle();
        if (!status.Visible || status.Parent != this || status.Text != "6轴台" || Bounds != idleBounds
            || status.Left < face.Right || status.Right > level.Left
            || status.Top != level.Top || status.Bottom != level.Bottom
            || level.RectangleToScreen(level.ClientRectangle) != volumeButton
            || replay.RectangleToScreen(replay.ClientRectangle) != replayButton)
            throw new InvalidOperationException("The active title did not stay on the same row as the fixed controls.");
        level.BeginGesture(center);
        level.UpdateGesture(new Point(center.X - Px(12), center.Y));
        slider.Value = 76;
        RenderFrame();
        if (legacyEdges) throw new InvalidOperationException("Per-pixel rounded edges were unavailable.");
        level.EndGesture(true);
        CloseVolumeStrip();
        const string longTitle = "莫泊致微设备测试会话";
        File.WriteAllText(unreadTitlePath, longTitle);
        File.Delete(playingTitlePath);
        RefreshPlayingTitle();
        if (!status.Visible || status.Text != longTitle || Bounds != idleBounds
            || replay.Action != PetAction.Replay)
            throw new InvalidOperationException("The unread title did not remain visible after playback.");
        var outsideButtons = PointToScreen(Point.Empty);
        level.RefreshHover(outsideButtons);
        replay.RefreshHover(outsideButtons);
        VerifyTitleRendering(screenshot);
        level.RefreshHover(level.PointToScreen(new Point(level.Width / 2, level.Height / 2)));
        VerifyTitleRendering(Path.ChangeExtension(screenshot, "volume-hover.png"));
        level.RefreshHover(outsideButtons);
        replay.RefreshHover(replay.PointToScreen(new Point(replay.Width / 2, replay.Height / 2)));
        VerifyTitleRendering(Path.ChangeExtension(screenshot, "replay-hover.png"));
        replay.RefreshHover(outsideButtons);
        VerifyTitleRendering(Path.ChangeExtension(screenshot, "hover-cleared.png"));
        VerifyMenuPlacements();
        File.WriteAllText(unreadTitlePath, "");
        RefreshPlayingTitle();
        if (status.Text != AppDisplayName || Bounds != idleBounds)
            throw new InvalidOperationException("The idle label did not return after reading.");
        ContextMenuStrip.Items["hideToTray"].PerformClick();
        if (Visible || ShowInTaskbar) throw new InvalidOperationException("The widget did not hide to the tray.");
        ShowWidget();
        if (!Visible) throw new InvalidOperationException("The tray could not restore the widget.");
        Close();
    }
}

internal sealed class SessionTitleLabel : Label
{
    protected override void OnPaint(PaintEventArgs e)
    {
        DrawTitle(e.Graphics, ClientRectangle);
    }

    internal void DrawTitle(Graphics graphics, Rectangle bounds)
    {
        TextRenderer.DrawText(graphics, Text, Font, bounds, ForeColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }
}

internal sealed class VolumeButton : Button
{
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        if (Focused && ShowFocusCues)
        {
            float center = Width / 2F;
            float y = Height * .8F;
            using (var pen = new Pen(Color.FromArgb(140, ForeColor), Math.Max(1F, Height / 28F)))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.DrawLine(pen, center - Height / 9F, y, center + Height / 9F, y);
            }
        }
    }
}

internal static class RoundedSurface
{
    internal static int PillAlpha(Rectangle bounds, int x, int y)
    {
        if (!bounds.Contains(x, y)) return 0;
        double radius = Math.Min(bounds.Width, bounds.Height) / 2.0;
        double dx = Math.Max(0, radius - Math.Min(x - bounds.Left + .5, bounds.Right - x - .5));
        double dy = Math.Max(0, radius - Math.Min(y - bounds.Top + .5, bounds.Bottom - y - .5));
        if (dx == 0 || dy == 0) return 255;
        double coverage = Math.Max(0, Math.Min(1, radius + .5 - Math.Sqrt(dx * dx + dy * dy)));
        return (int)Math.Round(255 * coverage);
    }

    internal static int SurfaceAlpha(Rectangle background, Rectangle hitArea, int x, int y, int hitAlpha)
    {
        int alpha = PillAlpha(background, x, y);
        // A nearly transparent pixel keeps the original layered-window hit area.
        if (alpha >= hitAlpha) return alpha;
        return PillAlpha(hitArea, x, y) != 0 ? hitAlpha : 0;
    }

    public static bool Present(IntPtr window, Bitmap frame, Rectangle background, byte opacity)
    {
        int width = frame.Width, height = frame.Height;
        var hitArea = new Rectangle(0, 0, width, height);
        int hitAlpha = (255 + Math.Max(1, (int)opacity) - 1) / Math.Max(1, (int)opacity);
        var pixels = new int[width * height];
        var bitmap = frame.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int row = 0; row < height; row++)
                Marshal.Copy(IntPtr.Add(bitmap.Scan0, row * bitmap.Stride), pixels, row * width, width);
        }
        finally { frame.UnlockBits(bitmap); }

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int index = y * width + x;
                int alpha = SurfaceAlpha(background, hitArea, x, y, hitAlpha);
                if (alpha == 255)
                {
                    pixels[index] |= unchecked((int)0xFF000000);
                    continue;
                }
                int rgb = pixels[index];
                int red = ((rgb >> 16) & 255) * alpha / 255;
                int green = ((rgb >> 8) & 255) * alpha / 255;
                int blue = (rgb & 255) * alpha / 255;
                pixels[index] = (alpha << 24) | (red << 16) | (green << 8) | blue;
            }
        }

        var header = new BitmapHeader { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        IntPtr bits;
        IntPtr dib = CreateDIBSection(IntPtr.Zero, ref header, 0, out bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero) return false;
        IntPtr dc = IntPtr.Zero;
        IntPtr previous = IntPtr.Zero;
        try
        {
            dc = CreateCompatibleDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) return false;
            previous = SelectObject(dc, dib);
            if (previous == IntPtr.Zero || previous == new IntPtr(-1)) return false;
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            var size = new NativePoint { X = width, Y = height };
            var origin = new NativePoint();
            var blend = new Blend { Opacity = opacity, Format = 1 };
            return UpdateLayeredWindow(window, IntPtr.Zero, IntPtr.Zero, ref size, dc, ref origin, 0, ref blend, 2);
        }
        finally
        {
            if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(dc, previous);
            if (dc != IntPtr.Zero) DeleteDC(dc);
            DeleteObject(dib);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blend { public byte Operation, Flags, Opacity, Format; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XResolution, YResolution;
        public uint Colors, ImportantColors;
    }

    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapHeader header,
        uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen,
        IntPtr target, ref NativePoint size, IntPtr source, ref NativePoint position, uint key, ref Blend blend, uint flags);
}

internal static class PetTheme
{
    public static readonly Color Surface = Color.Black;
    public static readonly Color Border = Color.FromArgb(42, 43, 51);
    public static readonly Color Text = Color.FromArgb(237, 237, 243);
    public static readonly Color Secondary = Color.FromArgb(166, 168, 181);
    public static readonly Color Accent = Color.FromArgb(189, 180, 250);

    public static GraphicsPath Round(RectangleF bounds, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        var path = new GraphicsPath();
        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal sealed class VolumeSlider : Control
{
    private int volume;
    public event EventHandler ValueChanged;

    public VolumeSlider()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
        TabStop = true;
        Cursor = Cursors.Hand;
        AccessibleRole = AccessibleRole.Slider;
    }

    public int Value
    {
        get { return volume; }
        set
        {
            value = Math.Max(0, Math.Min(VoiceVolume.Maximum, value));
            if (volume == value) return;
            volume = value;
            Invalidate();
            if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1);
            if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
        }
    }

    protected override AccessibleObject CreateAccessibilityInstance()
    {
        return new SliderAccessibility(this);
    }

    private sealed class SliderAccessibility : ControlAccessibleObject
    {
        private readonly VolumeSlider slider;

        public SliderAccessibility(VolumeSlider slider) : base(slider) { this.slider = slider; }

        public override string Value
        {
            get { return slider.Value + "%"; }
            set
            {
                int level;
                if (value != null && int.TryParse(value.TrimEnd('%'), out level)) slider.Value = level;
            }
        }
    }

    private float TrackInset { get { return Height / 4F; } }
    private float TrackLength { get { return Math.Max(1, Width - TrackInset * 2); } }

    private PointF TrackPoint(float position)
    {
        return new PointF(TrackInset + position, Height / 2F);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float thickness = Math.Max(2F, Height / 11F);
        var start = TrackPoint(0);
        var knob = TrackPoint(TrackLength * volume / VoiceVolume.Maximum);
        using (var track = new Pen(PetTheme.Border, thickness))
        using (var fill = new Pen(PetTheme.Accent, thickness))
        using (var thumb = new SolidBrush(PetTheme.Text))
        {
            track.StartCap = track.EndCap = fill.StartCap = fill.EndCap = LineCap.Round;
            g.DrawLine(track, start, TrackPoint(TrackLength));
            if (volume > 0) g.DrawLine(fill, start, knob);
            float radius = Math.Max(3F, thickness * 1.2F);
            g.FillEllipse(thumb, knob.X - radius, knob.Y - radius, radius * 2, radius * 2);
        }
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, ClientRectangle, PetTheme.Accent, PetTheme.Surface);
    }

    internal int ValueAt(Point point)
    {
        int value = ValueDelta(point.X - TrackInset);
        return Math.Max(0, Math.Min(VoiceVolume.Maximum, value));
    }

    internal int ValueDelta(float distance)
    {
        return (int)Math.Round(VoiceVolume.Maximum * distance / TrackLength);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        Focus();
        Capture = true;
        Value = ValueAt(e.Location);
    }
    protected override void OnMouseMove(MouseEventArgs e) { if (Capture) Value = ValueAt(e.Location); }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) Capture = false;
        base.OnMouseUp(e);
    }
    protected override void OnMouseWheel(MouseEventArgs e) { Value += e.Delta / 120 * 5; }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override bool IsInputKey(Keys keyData)
    {
        switch (keyData & Keys.KeyCode)
        {
            case Keys.Left: case Keys.Right: case Keys.Up: case Keys.Down:
            case Keys.Home: case Keys.End: case Keys.PageDown: case Keys.PageUp: return true;
            default: return base.IsInputKey(keyData);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            case Keys.Left: case Keys.Down: Value--; break;
            case Keys.Right: case Keys.Up: Value++; break;
            case Keys.PageDown: Value -= 10; break;
            case Keys.PageUp: Value += 10; break;
            case Keys.Home: Value = 0; break;
            case Keys.End: Value = VoiceVolume.Maximum; break;
            default: base.OnKeyDown(e); return;
        }
        e.Handled = true;
    }
}

internal enum PetAction { Volume, Replay, Pause, Resume }

internal class PetButton : Button
{
    internal const int IconOffset = 4;
    private bool hover;
    public PetAction Action { get; set; }
    public bool Muted { get; set; }
    public PetButton(PetAction action, string name)
    {
        Action = action;
        AccessibleName = name;
        Cursor = Cursors.Hand;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
    }

    internal void RefreshHover(Point pointer)
    {
        bool inside = Visible && Enabled && IsHandleCreated
            && ClientRectangle.Contains(PointToClient(pointer));
        if (hover == inside) return;
        hover = inside;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        RefreshHover(Cursor.Position);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (!hover) return;
        hover = false;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(PetTheme.Surface);
        DrawGlyph(g, ClientRectangle, Action == PetAction.Volume ? 2 : 0);
    }

    internal void DrawGlyph(Graphics g, Rectangle bounds, int extraOffset)
    {
        GraphicsState state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TranslateTransform(bounds.Left + bounds.Width * .5F, bounds.Top + bounds.Height * .5F);
        float scale = bounds.Height / 30F;
        g.ScaleTransform(scale, scale);
        g.TranslateTransform(IconOffset + extraOffset, 0);
        bool highlighted = Enabled && hover;
        Color iconColor = Enabled ? (highlighted ? PetTheme.Accent : PetTheme.Secondary) : PetTheme.Border;
        using (var pen = new Pen(iconColor, 1.35F))
        {
            pen.StartCap = pen.EndCap = LineCap.Round;
            if (Action == PetAction.Volume)
            {
                g.DrawPolygon(pen, new[] { new PointF(-5, -1.8F), new PointF(-2.7F, -1.8F),
                    new PointF(.3F, -4.5F), new PointF(.3F, 4.5F), new PointF(-2.7F, 1.8F), new PointF(-5, 1.8F) });
                if (Muted)
                {
                    g.DrawLine(pen, 2.7F, -1.5F, 5.7F, 1.5F);
                    g.DrawLine(pen, 2.7F, 1.5F, 5.7F, -1.5F);
                }
                else
                {
                    g.DrawArc(pen, -.8F, -3, 5, 6, -48, 96);
                    g.DrawArc(pen, -2, -4.7F, 9, 9.4F, -46, 92);
                }
            }
            else if (Action == PetAction.Pause || Action == PetAction.Resume)
            {
                if (Action == PetAction.Resume)
                    g.DrawPolygon(pen, new[] { new PointF(-2.5F, -4), new PointF(3.5F, 0), new PointF(-2.5F, 4) });
                else
                {
                    g.DrawLine(pen, -2F, -3.5F, -2F, 3.5F);
                    g.DrawLine(pen, 2F, -3.5F, 2F, 3.5F);
                }
            }
            else
            {
                g.DrawArc(pen, -5, -5, 10, 10, -142, 290);
                g.DrawLines(pen, new[] { new PointF(-5, -5.5F), new PointF(-5, -1.5F), new PointF(-1, -1.5F) });
            }
        }
        if (Focused && ShowFocusCues)
        {
            using (var pen = new Pen(Color.FromArgb(140, PetTheme.Accent), 1F))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                g.DrawLine(pen, -2.5F, 9F, 2.5F, 9F);
            }
        }
        g.Restore(state);
    }
}

internal sealed class VolumeKey : PetButton
{
    private readonly System.Windows.Forms.Timer hold = new System.Windows.Forms.Timer { Interval = 170 };
    private bool pressed;
    private bool moved;
    private int startX;
    public bool IsAdjusting { get; private set; }
    public event EventHandler AdjustmentChanged;
    public event Action<int> TrackMoved;
    public event EventHandler PrecisionRequested;

    public VolumeKey() : base(PetAction.Volume, "调节播报音量")
    {
        SetStyle(ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, false);
        hold.Tick += delegate { ShowTrack(); };
    }

    internal void BeginGesture(Point location)
    {
        pressed = true;
        moved = false;
        startX = location.X;
        hold.Start();
    }

    private void ShowTrack()
    {
        hold.Stop();
        if (!pressed || IsAdjusting) return;
        IsAdjusting = true;
        if (AdjustmentChanged != null) AdjustmentChanged(this, EventArgs.Empty);
    }

    internal void UpdateGesture(Point location)
    {
        int distance = location.X - startX;
        if (!pressed || (!moved && Math.Abs(distance) < Math.Max(3, Height * 4 / 30))) return;
        moved = true;
        ShowTrack();
        if (TrackMoved != null) TrackMoved(distance);
    }

    internal void EndGesture(bool releasedOnButton)
    {
        bool click = pressed && !IsAdjusting && releasedOnButton;
        pressed = false;
        hold.Stop();
        if (IsAdjusting)
        {
            IsAdjusting = false;
            if (AdjustmentChanged != null) AdjustmentChanged(this, EventArgs.Empty);
        }
        if (click) OnClick(EventArgs.Empty);
    }

    internal void RequestPrecision()
    {
        if (PrecisionRequested != null) PrecisionRequested(this, EventArgs.Empty);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) { base.OnMouseDown(e); return; }
        Focus();
        BeginGesture(e.Location);
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Capture) UpdateGesture(e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) { base.OnMouseUp(e); return; }
        UpdateGesture(e.Location);
        EndGesture(ClientRectangle.Contains(e.Location));
        Capture = false;
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && pressed) EndGesture(false);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x007B) // WM_CONTEXTMENU
        {
            if (!pressed) RequestPrecision();
            message.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref message);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            pressed = false;
            hold.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class PetFace : Control
{
    public bool Muted { get; set; }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(Width / 22F, Height / 22F);
        DrawWave(g, Muted);
    }

    public static void DrawWave(Graphics g, bool muted)
    {
        var disk = new RectangleF(.5F, .5F, 21, 21);
        using (var color = new SolidBrush(Color.FromArgb(23, 20, 35)))
        using (var outline = new Pen(Color.FromArgb(57, 47, 83), .75F))
        using (var line = new Pen(PetTheme.Accent, 1.45F))
        {
            g.FillEllipse(color, disk);
            g.DrawEllipse(outline, disk);
            line.StartCap = line.EndCap = LineCap.Round;
            float[] bars = muted ? new[] { .6F, .6F, .6F, .6F, .6F } : new[] { 1F, 2.6F, 4.5F, 2.6F, 1F };
            for (int i = 0; i < bars.Length; i++) g.DrawLine(line, 5.4F + i * 2.8F, 11F - bars[i], 5.4F + i * 2.8F, 11F + bars[i]);
        }
    }
}
