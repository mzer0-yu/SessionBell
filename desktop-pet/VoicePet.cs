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
            using (var pet = new PetWindow(args[1]))
                pet.VerifyControls(args[2]);
            return 0;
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
        string temporary = Path.Combine(Path.GetDirectoryName(path), ".pet-volume-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, volume.ToString(CultureInfo.InvariantCulture) + "\n", new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }
}

internal sealed class PetWindow : Form
{
    private const string AppDisplayName = "SessionBell";
    private const int IdleWidth = 102;
    private const int BarHeight = 40;
    private const int DefaultOpacity = 80;
    private const string LevelHint = "点击调节播报音量";
    private readonly VoiceVolume store;
    private readonly VolumeSlider slider;
    private readonly VolumePopup volumePopup;
    private readonly PetButton level;
    private readonly VolumeButton mute;
    private readonly Label status;
    private readonly PetButton replay;
    private readonly PetFace face;
    private readonly ToolTip hints;
    private readonly NotifyIcon tray;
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
    private int windowOpacity = DefaultOpacity;
    private bool popupFollowsPointer;
    private readonly Stopwatch popupPointerAway = new Stopwatch();

    public PetWindow(string path, EventWaitHandle activate = null, EventWaitHandle shutdown = null)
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
        ClientSize = new Size(IdleWidth, BarHeight);
        StartPosition = FormStartPosition.Manual;
        Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.Right - Width - 20, area.Bottom - Height - 20);
        TopMost = true;
        ShowIcon = false;
        ShowInTaskbar = false;

        face = new PetFace { AccessibleName = AppDisplayName };
        status = new Label { Text = AppDisplayName, ForeColor = PetTheme.Text, TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true };
        slider = new VolumeSlider { AccessibleName = "播报音量", BackColor = PetTheme.Surface };
        mute = new VolumeButton { ForeColor = PetTheme.Accent, BackColor = PetTheme.Surface, Cursor = Cursors.Hand };
        volumePopup = new VolumePopup(slider, mute);
        level = new PetButton(PetAction.Volume, "调节播报音量") { TabIndex = 1 };
        replay = new PetButton(PetAction.Replay, "重放上一条播报") { TabIndex = 2 };
        replay.Click += delegate {
            if (replay.Action == PetAction.Replay) ReplayLast();
            else TogglePause();
        };
        hints = new ToolTip();
        hints.SetToolTip(slider, "播报音量");
        hints.SetToolTip(level, LevelHint);
        level.Click += delegate {
            if (volumePopup.Visible) volumePopup.Hide();
            else ShowVolumePopup();
        };
        level.PreviewKeyDown += delegate(object sender, PreviewKeyDownEventArgs e) {
            if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down) e.IsInputKey = true;
        };
        level.KeyDown += delegate(object sender, KeyEventArgs e) {
            if (e.KeyCode == Keys.Escape && volumePopup.Visible) {
                volumePopup.Hide();
                e.Handled = true;
                return;
            }
            if (e.KeyCode != Keys.Up && e.KeyCode != Keys.Down) return;
            slider.Value += e.KeyCode == Keys.Up ? 5 : -5;
            e.Handled = true;
        };
        hints.SetToolTip(replay, "重放上一条播报");

        var trayImage = CreateTrayIcon();
        var trayMenu = new ContextMenuStrip();
        var hideItem = trayMenu.Items.Add("收起到系统托盘");
        hideItem.Name = "hideToTray";
        hideItem.Click += delegate { Hide(); };
        var showItem = trayMenu.Items.Add("显示 SessionBell");
        showItem.Click += delegate { ShowWidget(); };
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("退出 SessionBell").Click += delegate { Close(); };
        trayMenu.Opening += delegate {
            volumePopup.Hide();
            hideItem.Visible = Visible;
            showItem.Visible = !Visible;
        };
        trayMenu.Opened += delegate { PositionWidgetMenu(trayMenu); };
        ContextMenuStrip = trayMenu;
        tray = new NotifyIcon { Text = AppDisplayName, Icon = trayImage, ContextMenuStrip = trayMenu, Visible = true };
        tray.MouseClick += delegate(object sender, MouseEventArgs e) {
            if (e.Button != MouseButtons.Left) return;
            if (Visible) Hide(); else ShowWidget();
        };

        Controls.AddRange(new Control[] { face, status, level, replay });
        foreach (Control control in Controls)
        {
            control.ContextMenuStrip = trayMenu;
            control.Invalidated += delegate { QueueFrame(); };
            control.GotFocus += delegate { QueueFrame(); };
            control.LostFocus += delegate { QueueFrame(); };
        }
        foreach (Control handle in new Control[] { this, face, status }) handle.MouseDown += BeginDrag;

        try { slider.Value = store.Read(); }
        catch (IOException) { slider.Value = 100; hints.SetToolTip(level, "读取播报音量失败"); }
        catch (UnauthorizedAccessException) { slider.Value = 100; hints.SetToolTip(level, "读取播报音量失败"); }
        if (slider.Value > 0) previousVolume = slider.Value;
        if (slider.Value == 0) status.Text = "已静音";
        UpdateLevel();

        saveTimer = new System.Windows.Forms.Timer { Interval = 50 };
        saveTimer.Tick += delegate { SaveLevel(); };
        slider.ValueChanged += delegate {
            if (slider.Value > 0) previousVolume = slider.Value;
            UpdateLevel();
            if (!saveTimer.Enabled) saveTimer.Start();
        };
        mute.Click += delegate {
            slider.Value = slider.Value == 0 ? previousVolume : 0;
            SaveLevel();
        };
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
                level.RefreshHover(pointer);
                replay.RefreshHover(pointer);
            }
            if (volumePopup.Visible && !slider.Capture) RefreshVolumePopup();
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
            volumePopup.Dispose();
            tray.Visible = false;
            tray.Dispose();
            trayMenu.Dispose();
            trayImage.Dispose();
            if (titleFont != null) titleFont.Dispose();
            if (hanTitleFont != null) hanTitleFont.Dispose();
            if (valueFont != null) valueFont.Dispose();
            if (replayProcess != null) replayProcess.Dispose();
        };
        refresh.Start();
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
        if (volumePopup.Visible) volumePopup.UpdateFrame(windowOpacity);
        if (legacyEdges) Opacity = windowOpacity / 100.0;
        else QueueFrame();
    }

    private void ShowVolumePopup()
    {
        if (!Visible || volumePopup.Visible || ContextMenuStrip.Visible) return;
        hints.Hide(level);
        popupPointerAway.Reset();
        popupFollowsPointer = level.RectangleToScreen(level.ClientRectangle).Contains(Cursor.Position);
        volumePopup.Size = new Size(Px(145), Px(27));
        volumePopup.Location = PopupLocation(volumePopup.Size);
        volumePopup.Show(this);
        volumePopup.Location = PopupLocation(volumePopup.Size);
        volumePopup.UpdateFrame(windowOpacity);
    }

    private void RefreshVolumePopup()
    {
        var button = level.RectangleToScreen(level.ClientRectangle);
        var popup = volumePopup.Bounds;
        var cursor = Cursor.Position;
        // Allow the pointer to cross the gap between the trigger and the slider.
        int top = Math.Min(button.Top, popup.Bottom);
        int bottom = Math.Max(button.Bottom, popup.Top);
        var corridor = Rectangle.FromLTRB(button.Left, top, button.Right, bottom);
        if (popup.Contains(cursor) || corridor.Contains(cursor))
        {
            popupFollowsPointer = true;
            popupPointerAway.Reset();
        }
        else if (popupFollowsPointer)
        {
            if (!popupPointerAway.IsRunning) popupPointerAway.Start();
            else if (popupPointerAway.ElapsedMilliseconds >= 300) volumePopup.Hide();
        }
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        if (volumePopup != null && volumePopup.Visible)
            volumePopup.Location = PopupLocation(volumePopup.Size);
    }

    private void Reflow()
    {
        int anchor = Right;
        var screen = Screen.FromControl(this).WorkingArea;
        ApplyLayout(dpi);
        Left = Math.Max(screen.Left, Math.Min(screen.Right - Width, anchor - Width));
    }

    private void PositionWidgetMenu(ContextMenuStrip menu)
    {
        var source = menu.SourceControl;
        if (source == null || (source != this && !Contains(source))) return;
        menu.Location = PopupLocation(menu.Size);
    }

    private Point PopupLocation(Size size)
    {
        Rectangle area = Screen.FromControl(this).WorkingArea;
        int gap = Px(4);
        int above = Top - gap - size.Height;
        int below = Bottom + gap;
        bool opensDown = Bounds.Top + Height / 2 < area.Top + area.Height / 2;
        int preferred = opensDown ? below : above;
        int alternate = opensDown ? above : below;
        int lastTop = Math.Max(area.Top, area.Bottom - size.Height);
        if ((preferred < area.Top || preferred > lastTop) && alternate >= area.Top && alternate <= lastTop)
            preferred = alternate;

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
        mute.ForeColor = slider.Value == 0 ? PetTheme.Text : PetTheme.Accent;
        mute.AccessibleName = slider.Value == 0 ? "恢复播报" : "播报音量 " + mute.Text + "，点击静音";
        hints.SetToolTip(mute, slider.Value == 0 ? "点击恢复播报" : "点击静音");
        level.Muted = slider.Value == 0;
        level.AccessibleName = "调节播报音量 " + mute.Text;
        level.Invalidate();
        face.Muted = slider.Value == 0;
        face.Invalidate();
        RefreshReplay();
    }

    private string LevelStatus()
    {
        if (DisplayedTitle != null) return DisplayedTitle;
        if (slider.Value == 0) return "已静音";
        return replayProcess != null ? "重放中…" : AppDisplayName;
    }

    private bool SaveLevel()
    {
        saveTimer.Stop();
        try
        {
            store.Write(slider.Value);
            hints.SetToolTip(level, LevelHint);
            status.Text = LevelStatus();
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
            status.Text = LevelStatus();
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
        if (!changed) return;
        status.Text = LevelStatus();
        hints.SetToolTip(status, DisplayedTitle);
        Reflow();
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
            valueFont = new Font("Segoe UI", Px(12), FontStyle.Regular, GraphicsUnit.Pixel);
            mute.Font = valueFont;
            if (oldValue != null) oldValue.Dispose();
        }
        status.Font = HasHan(DisplayedTitle) ? hanTitleFont : titleFont;
        if (oldTitle != null) oldTitle.Dispose();
        if (oldHanTitle != null) oldHanTitle.Dispose();

        int extra = 0;
        if (DisplayedTitle != null)
        {
            int available = Screen.FromControl(this).WorkingArea.Width - Px(IdleWidth);
            int requested = TextRenderer.MeasureText(DisplayedTitle, status.Font).Width + Px(8);
            extra = Math.Max(0, Math.Min(Math.Min(Px(200), available), requested));
        }
        SuspendLayout();
        face.Bounds = new Rectangle(Px(9), Px(9), Px(22), Px(22));
        status.Bounds = new Rectangle(Px(37), Px(5), extra, Px(30));
        status.Visible = extra > 0;
        int controlsOffset = extra;
        level.Bounds = new Rectangle(Px(37) + controlsOffset, Px(5), Px(28), Px(30));
        replay.Bounds = new Rectangle(Px(67) + controlsOffset, Px(5), Px(23), Px(30));
        ClientSize = new Size(Px(IdleWidth) + controlsOffset, Px(BarHeight));
        ResumeLayout();
        Invalidate();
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
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var border = PetTheme.Round(new RectangleF(.5F, .5F, Width - 1, Height - 1), Height / 2F))
        using (var outline = new Pen(PetTheme.Border))
            e.Graphics.DrawPath(outline, border);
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
        if (!Visible && volumePopup != null) volumePopup.Hide();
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
                DrawToBitmap(frame, ClientRectangle);
                if (RoundedSurface.Present(Handle, frame, (byte)Math.Round(byte.MaxValue * (windowOpacity / 100.0)))) return;
            }
            legacyEdges = true;
            Opacity = windowOpacity / 100.0;
            SetLegacyRegion();
            Invalidate(true);
        }
        finally { renderingFrame = false; }
    }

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

    public void VerifyControls(string screenshot)
    {
        if (slider.Value != 64) throw new InvalidOperationException("Could not read starting volume.");
        Show();
        if (replay.Enabled) throw new InvalidOperationException("Replay should require cached audio.");
        File.WriteAllBytes(lastAnnouncement, new byte[] { 1 });
        RefreshReplay();
        if (!replay.Enabled) throw new InvalidOperationException("Replay did not detect cached audio.");
        slider.Value = 165;
        SaveLevel();
        if (store.Read() != 165 || mute.Text != "165%") throw new InvalidOperationException("Slider did not save.");
        level.PerformClick();
        mute.PerformClick();
        if (store.Read() != 0 || mute.Text != "0%" || !level.Muted || replay.Enabled) throw new InvalidOperationException("Mute did not save.");
        mute.PerformClick();
        if (store.Read() != 165 || level.Muted) throw new InvalidOperationException("Unmute did not restore volume.");
        level.PerformClick();
        int idleWidth = ClientSize.Width;
        if (status.Visible || slider.Visible || idleWidth != Px(IdleWidth))
            throw new InvalidOperationException("The idle widget did not stay compact.");
        level.PerformClick();
        if (!slider.Visible || volumePopup.Bounds.IntersectsWith(Bounds) || ClientSize.Width != idleWidth)
            throw new InvalidOperationException("The volume slider did not open vertically.");
        level.PerformClick();
        if (slider.Visible || ClientSize.Width != idleWidth) throw new InvalidOperationException("The volume popup did not close.");
        using (var current = Process.GetCurrentProcess())
            File.WriteAllText(playingTitlePath, current.Id + "\nDesktop notification playback tests");
        RefreshPlayingTitle();
        if (!status.Visible || status.Text != "Desktop notification playback tests" || ClientSize.Width <= idleWidth)
            throw new InvalidOperationException("The active title did not expand the widget.");
        File.WriteAllText(unreadTitlePath, "Desktop notification playback tests");
        File.Delete(playingTitlePath);
        RefreshPlayingTitle();
        if (!status.Visible || status.Text != "Desktop notification playback tests" || ClientSize.Width <= idleWidth || replay.Action != PetAction.Replay)
            throw new InvalidOperationException("The unread title did not remain visible after playback.");
        File.WriteAllText(unreadTitlePath, "");
        RefreshPlayingTitle();
        if (status.Visible || ClientSize.Width != idleWidth)
            throw new InvalidOperationException("The widget did not return to its idle width.");
        ContextMenuStrip.Items["hideToTray"].PerformClick();
        if (Visible || !tray.Visible || ShowInTaskbar) throw new InvalidOperationException("The widget did not hide to the tray.");
        ShowWidget();
        if (!Visible || !tray.Visible) throw new InvalidOperationException("The tray could not restore the widget.");
        RenderFrame();
        if (legacyEdges) throw new InvalidOperationException("Per-pixel rounded edges were unavailable.");
        using (var image = new Bitmap(Width, Height))
        {
            DrawToBitmap(image, new Rectangle(0, 0, Width, Height));
            image.Save(screenshot, System.Drawing.Imaging.ImageFormat.Png);
        }
        Close();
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

internal sealed class VolumePopup : Form
{
    private int opacity;
    private bool framePending;
    private bool legacyEdges;

    private readonly VolumeButton mute;

    public VolumePopup(VolumeSlider slider, VolumeButton mute)
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = PetTheme.Surface;
        this.mute = mute;
        slider.Dock = DockStyle.Fill;
        mute.Dock = DockStyle.Right;
        Controls.Add(slider);
        Controls.Add(mute);
        slider.Invalidated += delegate { QueueFrame(); };
        mute.Invalidated += delegate { QueueFrame(); };
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var options = base.CreateParams;
            options.ExStyle |= 0x80000 | 0x08000000; // WS_EX_LAYERED | WS_EX_NOACTIVATE
            return options;
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (mute != null)
        {
            Padding = new Padding(Height / 6, 0, Height / 6, 0);
            mute.Width = Height * 3 / 2;
        }
        if (legacyEdges) SetLegacyRegion();
        QueueFrame();
    }

    private void QueueFrame()
    {
        if (framePending || legacyEdges || !Visible || !IsHandleCreated || IsDisposed) return;
        framePending = true;
        BeginInvoke((MethodInvoker)delegate {
            framePending = false;
            UpdateFrame(opacity);
        });
    }

    public void UpdateFrame(int value)
    {
        opacity = value;
        if (!Visible || IsDisposed || Width < 1 || Height < 1) return;
        if (!legacyEdges)
        {
            using (var frame = new Bitmap(Width, Height, PixelFormat.Format32bppArgb))
            {
                DrawToBitmap(frame, ClientRectangle);
                if (RoundedSurface.Present(Handle, frame, (byte)Math.Round(byte.MaxValue * (opacity / 100.0)))) return;
            }
            legacyEdges = true;
            SetLegacyRegion();
        }
        Opacity = opacity / 100.0;
    }

    private void SetLegacyRegion()
    {
        using (var shape = PetTheme.Round(ClientRectangle, Height / 2F))
        {
            var previous = Region;
            Region = new Region(shape);
            if (previous != null) previous.Dispose();
        }
    }
}

internal static class RoundedSurface
{
    public static bool Present(IntPtr window, Bitmap frame, byte opacity)
    {
        int width = frame.Width, height = frame.Height;
        double radius = height / 2.0;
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
            double dy = Math.Max(0, radius - Math.Min(y + .5, height - y - .5));
            for (int x = 0; x < width; x++)
            {
                int index = y * width + x;
                double dx = Math.Max(0, radius - Math.Min(x + .5, width - x - .5));
                if (dx == 0 || dy == 0)
                {
                    pixels[index] |= unchecked((int)0xFF000000);
                    continue;
                }
                double coverage = Math.Max(0, Math.Min(1, radius + .5 - Math.Sqrt(dx * dx + dy * dy)));
                int alpha = (int)Math.Round(255 * coverage);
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

    private float PaddingX { get { return Height / 4F; } }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float y = Height / 2F, thickness = Math.Max(2F, Height / 11F);
        float knob = PaddingX + (Width - PaddingX * 2) * volume / VoiceVolume.Maximum;
        using (var track = new Pen(PetTheme.Border, thickness))
        using (var fill = new Pen(PetTheme.Accent, thickness))
        using (var thumb = new SolidBrush(PetTheme.Text))
        {
            track.StartCap = track.EndCap = fill.StartCap = fill.EndCap = LineCap.Round;
            g.DrawLine(track, PaddingX, y, Width - PaddingX, y);
            if (volume > 0) g.DrawLine(fill, PaddingX, y, knob, y);
            float radius = thickness * 1.32F;
            g.FillEllipse(thumb, knob - radius, y - radius, radius * 2, radius * 2);
        }
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, ClientRectangle, PetTheme.Accent, PetTheme.Surface);
    }

    private void SetPointer(int x)
    {
        Value = (int)Math.Round(VoiceVolume.Maximum * (x - PaddingX) / Math.Max(1, Width - PaddingX * 2));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        Focus();
        Capture = true;
        SetPointer(e.X);
    }
    protected override void OnMouseMove(MouseEventArgs e) { if (Capture) SetPointer(e.X); }
    protected override void OnMouseUp(MouseEventArgs e) { if (e.Button == MouseButtons.Left) Capture = false; }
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

internal sealed class PetButton : Button
{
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
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TranslateTransform(Width * .5F, Height * .5F);
        float scale = Height / 30F;
        g.ScaleTransform(scale, scale);
        Color iconColor = Enabled ? (hover ? PetTheme.Accent : PetTheme.Secondary) : PetTheme.Border;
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
