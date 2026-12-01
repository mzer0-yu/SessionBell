using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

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

internal sealed class WidgetLayout
{
    private const int MaxLength = 4096;
    internal static readonly WidgetLayout Default = ReadDefault();
    private readonly Dictionary<string, object> values;

    private WidgetLayout(Dictionary<string, object> values) { this.values = values; }
    internal int this[string key] { get { return (int)values[key]; } }
    internal string Anchor { get { return (string)values["windowAnchor"]; } }
    internal int OutlineInset { get { return (this["barHeight"] - this["logoSize"]) / 2 - this["margin"]; } }
    internal int LogoTop { get { return (this["barHeight"] - this["logoSize"]) / 2 + this["logoOffsetY"]; } }
    internal int ButtonTop { get { return (this["barHeight"] - this["buttonHeight"]) / 2 + this["buttonOffsetY"]; } }

    private static Dictionary<string, object> Parse(string json)
    {
        return new JavaScriptSerializer { MaxJsonLength = MaxLength, RecursionLimit = 4 }
            .Deserialize<Dictionary<string, object>>(json);
    }

    private static WidgetLayout ReadDefault()
    {
        using (var stream = typeof(WidgetLayout).Assembly.GetManifestResourceStream("SessionBell.Layout"))
        using (var reader = new StreamReader(stream))
        {
            var layout = new WidgetLayout(Parse(reader.ReadToEnd()));
            if (!layout.IsValid()) throw new InvalidDataException("Invalid built-in widget layout.");
            return layout;
        }
    }

    internal static WidgetLayout Read(string path, WidgetLayout current)
    {
        try
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
            {
                if (stream.Length > MaxLength) return current;
                var overrides = Parse(reader.ReadToEnd());
                if (overrides == null) return current;
                var merged = new Dictionary<string, object>(Default.values);
                foreach (var pair in overrides)
                {
                    object defaultValue;
                    if (!merged.TryGetValue(pair.Key, out defaultValue) || pair.Value == null ||
                        pair.Value.GetType() != defaultValue.GetType()) return current;
                    merged[pair.Key] = pair.Value;
                }
                var layout = new WidgetLayout(merged);
                return layout.IsValid() && !layout.SameSettings(current) ? layout : current;
            }
        }
        catch (FileNotFoundException) { return Default; }
        catch (IOException) { return current; }
        catch (UnauthorizedAccessException) { return current; }
        catch (ArgumentException) { return current; }
        catch (InvalidOperationException) { return current; }
    }

    private bool SameSettings(WidgetLayout other)
    {
        foreach (var pair in values)
            if (!Equals(pair.Value, other.values[pair.Key])) return false;
        return true;
    }

    internal bool SameAnchor(WidgetLayout other)
    {
        return Anchor == other.Anchor && this["screenMarginX"] == other["screenMarginX"]
            && this["screenMarginY"] == other["screenMarginY"];
    }

    private bool InRange(string key, int min, int max) { return this[key] >= min && this[key] <= max; }

    private bool IsValid()
    {
        if (!InRange("barWidth", 150, 500) || !InRange("barHeight", 32, 80) ||
            !InRange("logoSize", 16, 36) || !InRange("margin", 1, 20) ||
            !InRange("logoOffsetY", -8, 8) || !InRange("buttonOffsetY", -8, 8) ||
            !InRange("buttonHeight", 24, this["barHeight"]) ||
            !InRange("volumeWidth", 22, 64) || !InRange("replayWidth", 20, 64) ||
            !InRange("volumeIconOffset", -6, 6) || !InRange("replayIconOffset", -6, 6) ||
            !InRange("titleRightExtension", 0, 8) || !InRange("sliderReadoutWidth", 40, 90) ||
            !InRange("sliderInsetX", 1, 20) || !InRange("sliderInsetY", 1, (this["barHeight"] - 18) / 2) ||
            !InRange("menuGap", 0, 24) || !InRange("screenMarginX", 0, 200) || !InRange("screenMarginY", 0, 200))
            return false;
        if (!InRange("logoX", 0, this["barWidth"]) || !InRange("titleX", 0, this["barWidth"]) ||
            !InRange("volumeX", 0, this["barWidth"]) || !InRange("replayX", 0, this["barWidth"])) return false;
        float volumeCenter = this["volumeX"] + this["volumeWidth"] / 2F +
            (this["volumeIconOffset"] + 1) * (this["buttonHeight"] / 30F);
        float replayCenter = this["replayX"] + this["replayWidth"] / 2F +
            this["replayIconOffset"] * (this["buttonHeight"] / 30F);
        float scale = this["buttonHeight"] / 30F;
        return OutlineInset >= 1 && this["logoX"] >= OutlineInset &&
            LogoTop >= OutlineInset && LogoTop + this["logoSize"] <= this["barHeight"] - OutlineInset &&
            ButtonTop >= 0 && ButtonTop + this["buttonHeight"] <= this["barHeight"] &&
            this["titleX"] >= this["logoX"] + this["logoSize"] + 2 && this["volumeX"] - this["titleX"] >= 32 &&
            this["replayX"] >= this["volumeX"] + this["volumeWidth"] &&
            this["replayX"] + this["replayWidth"] <= this["barWidth"] - OutlineInset &&
            this["barWidth"] - 2 * this["sliderInsetX"] - this["sliderReadoutWidth"] >= 48 &&
            volumeCenter - this["volumeX"] >= this["titleRightExtension"] + 6.7F * scale &&
            replayCenter - volumeCenter >= 14 * scale &&
            (Anchor == "top-left" || Anchor == "top-right" || Anchor == "bottom-left" || Anchor == "bottom-right");
    }
}

internal sealed class PetWindow : Form
{
    private const string AppDisplayName = "SessionBell";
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
    private readonly Font menuFont;
    private bool trayDisposed;
    private readonly System.Windows.Forms.Timer saveTimer;
    private readonly string voiceDirectory;
    private readonly string layoutPath;
    private WidgetLayout layout;
    private readonly string backgroundOpacityPath;
    private readonly string foregroundOpacityPath;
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
    private int backgroundOpacity = DefaultOpacity;
    private int foregroundOpacity = DefaultOpacity;
    private bool precisionOpen;
    private bool volumePointerWasInside;
    private int volumeWheelRemainder;
    private HoverWheelHook hoverWheel;
    private long volumeFeedbackUntil;

    public PetWindow(string path, EventWaitHandle activate = null, EventWaitHandle shutdown = null, bool registerTray = true)
    {
        store = new VoiceVolume(path);
        voiceDirectory = Path.GetDirectoryName(path);
        layoutPath = Path.Combine(voiceDirectory, "layout.json");
        layout = WidgetLayout.Read(layoutPath, WidgetLayout.Default);
        backgroundOpacityPath = Path.Combine(voiceDirectory, "opacity.txt");
        foregroundOpacityPath = Path.Combine(voiceDirectory, "foreground-opacity.txt");
        backgroundOpacity = ReadOpacity(backgroundOpacityPath, backgroundOpacity);
        foregroundOpacity = ReadOpacity(foregroundOpacityPath, foregroundOpacity);
        lastAnnouncement = Path.Combine(voiceDirectory, "last-announcement.wav");
        playingTitlePath = Path.Combine(voiceDirectory, "playing-title.txt");
        unreadTitlePath = Path.Combine(voiceDirectory, "unread-title.txt");
        Text = AppDisplayName;
        Font = new Font("Microsoft YaHei UI", 9F);
        menuFont = CreateMenuFont();
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        BackColor = PetTheme.Surface;
        ClientSize = new Size(layout["barWidth"], layout["barHeight"]);
        StartPosition = FormStartPosition.Manual;
        Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = ConfiguredLocation(area);
        TopMost = true;
        ShowIcon = false;
        ShowInTaskbar = false;

        face = new PetFace { AccessibleName = AppDisplayName };
        status = new SessionTitleLabel { Text = AppDisplayName, ForeColor = PetTheme.Text };
        slider = new VolumeSlider { AccessibleName = "播报音量", BackColor = PetTheme.Surface };
        mute = new VolumeButton { ForeColor = PetTheme.Accent, BackColor = PetTheme.Surface };
        volumeStrip = new Panel { Visible = false, BackColor = PetTheme.Surface };
        volumeStrip.Controls.AddRange(new Control[] { slider, mute });
        slider.Invalidated += delegate { QueueFrame(); };
        mute.Invalidated += delegate { QueueFrame(); };
        level = new VolumeKey { TabIndex = 1 };
        replay = new PetButton(PetAction.Replay, "重放上一条播报") { TabIndex = 2 };
        foreach (Control control in new Control[] { this, face, status, level, replay, volumeStrip, slider, mute })
        {
            control.MouseWheel += AdjustVolumeWithWheel;
            control.MouseLeave += delegate { CheckVolumePointer(Cursor.Position); };
        }
        level.MouseCaptureChanged += CheckVolumeAfterCapture;
        slider.MouseCaptureChanged += CheckVolumeAfterCapture;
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
        var settingsRefresh = Stopwatch.StartNew();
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
            if (volumeFeedbackUntil != 0 && Stopwatch.GetTimestamp() >= volumeFeedbackUntil)
                ClearVolumeFeedback();
            if (settingsRefresh.ElapsedMilliseconds >= 1000)
            {
                settingsRefresh.Restart();
                RefreshOpacity();
                RefreshLayoutSettings();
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
            if (hoverWheel != null) hoverWheel.Stop();
            if (tray != null)
            {
                tray.Visible = false;
                tray.Dispose();
            }
            if (widgetMenu != null) widgetMenu.Dispose();
            if (trayMenu != null) trayMenu.Dispose();
            menuFont.Dispose();
            if (trayImage != null) trayImage.Dispose();
        }
        base.Dispose(disposing);
    }

    private static int ReadOpacity(string path, int previous)
    {
        try
        {
            int value;
            string text = File.ReadAllText(path).Trim();
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
                && value >= 1 && value <= 100 ? value : DefaultOpacity;
        }
        catch (FileNotFoundException) { return DefaultOpacity; }
        catch (IOException) { return previous; }
        catch (UnauthorizedAccessException) { return previous; }
    }

    private void RefreshOpacity()
    {
        int background = ReadOpacity(backgroundOpacityPath, backgroundOpacity);
        int foreground = ReadOpacity(foregroundOpacityPath, foregroundOpacity);
        if (background == backgroundOpacity && foreground == foregroundOpacity) return;
        backgroundOpacity = background;
        foregroundOpacity = foreground;
        if (legacyEdges) Opacity = backgroundOpacity / 100.0;
        else QueueFrame();
    }

    private static byte OpacityByte(int percent) { return (byte)((percent * 255 + 50) / 100); }

    private void ShowVolumeStrip()
    {
        ClearVolumeFeedback();
        volumePointerWasInside = Bounds.Contains(Cursor.Position);
        precisionOpen = true;
        hints.Hide(level);
        volumeStrip.BringToFront();
        volumeStrip.Show();
        QueueFrame();
    }

    private void CloseVolumeStrip()
    {
        ClearVolumeFeedback();
        precisionOpen = false;
        volumePointerWasInside = false;
        volumeWheelRemainder = 0;
        if (volumeStrip == null || volumeStrip.IsDisposed) return;
        bool restoreFocus = volumeStrip.ContainsFocus && Visible;
        volumeStrip.Hide();
        if (restoreFocus) level.Focus();
        QueueFrame();
    }

    private void CheckVolumePointer(Point pointer)
    {
        if (!IsHandleCreated || IsDisposed || Disposing) return;
        Point local = PointToClient(pointer);
        bool inside = RoundedSurface.ContainsHit(ClientRectangle, local.X, local.Y);
        if (!inside)
        {
            volumeWheelRemainder = 0;
            ClearVolumeFeedback();
        }
        if (!precisionOpen) return;
        if (inside) volumePointerWasInside = true;
        else if (volumePointerWasInside && !level.IsAdjusting && !slider.Capture) CloseVolumeStrip();
    }

    private void CheckVolumeAfterCapture(object sender, EventArgs e)
    {
        if (!((Control)sender).Capture && IsHandleCreated && !IsDisposed && !Disposing)
            BeginInvoke((MethodInvoker)delegate { if (Visible) CheckVolumePointer(Cursor.Position); });
    }

    private void ClearVolumeFeedback()
    {
        if (volumeFeedbackUntil == 0) return;
        volumeFeedbackUntil = 0;
        QueueFrame();
    }

    private void AdjustVolumeWithWheel(object sender, MouseEventArgs e)
    {
        var point = PointToClient(((Control)sender).PointToScreen(e.Location));
        if (!Visible || !RoundedSurface.ContainsHit(ClientRectangle, point.X, point.Y)) return;
        var message = e as HandledMouseEventArgs;
        if (message != null) message.Handled = true;
        ApplyVolumeWheel(e.Delta);
    }

    private bool QueueHoveredWheel(Point pointer, int delta)
    {
        if (!Visible || IsDisposed || !IsHandleCreated) return false;
        Point local = PointToClient(pointer);
        if (!RoundedSurface.ContainsHit(ClientRectangle, local.X, local.Y) ||
            !HoverWheelHook.IsOverWindow(pointer, Handle)) return false;
        BeginInvoke((MethodInvoker)delegate { if (Visible && !IsDisposed) ApplyVolumeWheel(delta); });
        return true;
    }

    private void ApplyVolumeWheel(int delta)
    {
        volumeWheelRemainder += delta;
        int steps = volumeWheelRemainder / 120;
        volumeWheelRemainder %= 120;
        if (steps == 0) return;
        int previous = slider.Value;
        slider.Value += steps * 5;
        if (level.IsAdjusting) stripStartVolume += slider.Value - previous;
        if (!precisionOpen)
        {
            volumeFeedbackUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3 / 2;
            QueueFrame();
        }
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
        StyleMenu(menu, false);
        var hideItem = menu.Items.Add("收起到系统托盘");
        hideItem.Name = "hideToTray";
        hideItem.Click += delegate { Hide(); };
        var showItem = menu.Items.Add("显示 SessionBell");
        showItem.Click += delegate { ShowWidget(); };
        var readStop = new ToolStripMenuItem("已读后怎么处理") { Name = "readStop" };
        StyleMenu((ToolStripDropDownMenu)readStop.DropDown, true);
        foreach (var choice in new[] {
            new ToolStripMenuItem("立即停止") { Tag = "0" },
            new ToolStripMenuItem("500 毫秒淡出") { Tag = "500" },
            new ToolStripMenuItem("1 秒淡出") { Tag = "1000" },
            new ToolStripMenuItem("继续播完") { Tag = "continue" },
        })
        {
            choice.Click += delegate {
                SaveMenuSetting("read-stop.txt", (string)choice.Tag, "无法保存已读后的播报设置。");
            };
            readStop.DropDownItems.Add(choice);
        }
        menu.Items.Add(readStop);
        var handoff = new ToolStripMenuItem("播报前确认") { Name = "handoffDelay" };
        StyleMenu((ToolStripDropDownMenu)handoff.DropDown, true);
        foreach (int milliseconds in new[] { 1600, 1200, 800 })
        {
            string value = milliseconds.ToString(CultureInfo.InvariantCulture);
            var choice = new ToolStripMenuItem(value + " 毫秒") { Tag = milliseconds };
            choice.Click += delegate {
                SaveMenuSetting("handoff-delay-ms.txt", value, "无法保存播报前确认时间。");
            };
            handoff.DropDownItems.Add(choice);
        }
        menu.Items.Add(handoff);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出 SessionBell").Click += delegate { Close(); };
        menu.Opening += delegate {
            CloseVolumeStrip();
            hideItem.Visible = Visible;
            showItem.Visible = !Visible;
            string current = ReadStopSelection();
            foreach (ToolStripMenuItem item in readStop.DropDownItems)
                item.Checked = (string)item.Tag == current;
            RefreshHandoffMenu(handoff);
        };
        return menu;
    }

    private static Font CreateMenuFont()
    {
        var font = new Font("Microsoft YaHei UI", 10F);
        if (string.Equals(font.Name, "Microsoft YaHei UI", StringComparison.OrdinalIgnoreCase))
            return font;
        font.Dispose();
        return new Font(SystemFonts.MessageBoxFont.FontFamily, 10F);
    }

    private void StyleMenu(ToolStripDropDownMenu menu, bool showChecks)
    {
        menu.Font = menuFont;
        menu.ShowImageMargin = false;
        menu.ShowCheckMargin = showChecks;
        if (!SystemInformation.HighContrast)
            menu.Renderer = new PetMenuRenderer();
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

    private void RefreshHandoffMenu(ToolStripMenuItem menu)
    {
        int current;
        if (!int.TryParse(ReadSetting("handoff-delay-ms.txt"), NumberStyles.None, CultureInfo.InvariantCulture, out current))
            current = 1800;
        menu.Text = "播报前确认（" + current.ToString(CultureInfo.InvariantCulture) + " 毫秒）";
        foreach (ToolStripMenuItem item in menu.DropDownItems)
            item.Checked = (int)item.Tag == current;
    }

    private void SaveMenuSetting(string file, string value, string error)
    {
        try { VoiceVolume.WriteSetting(Path.Combine(voiceDirectory, file), value); }
        catch (IOException) { MessageBox.Show(this, error, AppDisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error); }
        catch (UnauthorizedAccessException) { MessageBox.Show(this, error, AppDisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private Point PopupLocation(Size size)
    {
        Rectangle area = Screen.FromControl(this).WorkingArea;
        int gap = Px(layout["menuGap"]);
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

    private Point ConfiguredLocation(Rectangle area)
    {
        int x = layout.Anchor.EndsWith("right", StringComparison.Ordinal)
            ? area.Right - Width - Px(layout["screenMarginX"]) : area.Left + Px(layout["screenMarginX"]);
        int y = layout.Anchor.StartsWith("bottom", StringComparison.Ordinal)
            ? area.Bottom - Height - Px(layout["screenMarginY"]) : area.Top + Px(layout["screenMarginY"]);
        return FitOnScreen(new Point(x, y), area);
    }

    private Point FitOnScreen(Point point, Rectangle area)
    {
        return new Point(Math.Max(area.Left, Math.Min(point.X, area.Right - Width)),
            Math.Max(area.Top, Math.Min(point.Y, area.Bottom - Height)));
    }

    private void RefreshLayoutSettings()
    {
        if (Capture || level.IsAdjusting || slider.Capture) return;
        WidgetLayout next = WidgetLayout.Read(layoutPath, layout);
        if (next == layout) return;
        bool reanchor = !next.SameAnchor(layout);
        Rectangle area = Screen.FromControl(this).WorkingArea;
        layout = next;
        ApplyLayout(dpi);
        Location = reanchor ? ConfiguredLocation(area) : FitOnScreen(Location, area);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.FromControl(this).WorkingArea;
        int displayDpi = 96;
        try { displayDpi = (int)GetDpiForWindow(Handle); }
        catch (EntryPointNotFoundException) { using (var graphics = CreateGraphics()) displayDpi = (int)graphics.DpiX; }
        ApplyLayout(displayDpi);
        Location = ConfiguredLocation(area);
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
        int logoSize = layout["logoSize"];
        int buttonHeight = layout["buttonHeight"];
        int buttonTop = Px(layout.ButtonTop);
        face.Bounds = new Rectangle(Px(layout["logoX"]), Px(layout.LogoTop),
            Px(logoSize), Px(logoSize));
        level.Bounds = new Rectangle(Px(layout["volumeX"]), buttonTop, Px(layout["volumeWidth"]), Px(buttonHeight));
        level.GlyphOffset = layout["volumeIconOffset"];
        int titleLeft = Px(layout["titleX"]);
        status.Bounds = new Rectangle(titleLeft, level.Top, level.Left - titleLeft, level.Height);
        replay.Bounds = new Rectangle(Px(layout["replayX"]), buttonTop, Px(layout["replayWidth"]), Px(buttonHeight));
        replay.GlyphOffset = layout["replayIconOffset"];
        ClientSize = new Size(Px(layout["barWidth"]), Px(layout["barHeight"]));
        volumeStrip.Bounds = new Rectangle(Px(layout["sliderInsetX"]), Px(layout["sliderInsetY"]),
            ClientSize.Width - Px(2 * layout["sliderInsetX"]), ClientSize.Height - Px(2 * layout["sliderInsetY"]));
        int readoutWidth = Px(layout["sliderReadoutWidth"]);
        mute.Bounds = new Rectangle(volumeStrip.Width - readoutWidth, 0, readoutWidth, volumeStrip.Height);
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
        if (legacyEdges) DrawOutline(e.Graphics);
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
        if (Visible && IsHandleCreated)
        {
            if (hoverWheel == null) hoverWheel = new HoverWheelHook(QueueHoveredWheel);
            hoverWheel.Start();
        }
        else
        {
            if (hoverWheel != null) hoverWheel.Stop();
            CloseVolumeStrip();
        }
        QueueFrame();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (hoverWheel != null) hoverWheel.Stop();
        base.OnHandleDestroyed(e);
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
                    OpacityByte(backgroundOpacity), OpacityByte(foregroundOpacity))) return;
            }
            legacyEdges = true;
            Opacity = backgroundOpacity / 100.0;
            SetLegacyRegion();
            Invalidate(true);
        }
        finally { renderingFrame = false; }
    }

    private void DrawWidgetFrame(Bitmap frame)
    {
        using (var graphics = Graphics.FromImage(frame))
        {
            if (!volumeStrip.Visible)
            {
                face.DrawFace(graphics, face.Bounds);
                var numberBounds = RectangleF.Empty;
                if (volumeFeedbackUntil != 0)
                {
                    float center = level.GlyphOriginX(level.Bounds) + level.Height / 30F;
                    float right = Math.Min(center + 14.25F * level.Height / 30F,
                        replay.GlyphOriginX(replay.Bounds) - 6.5F * replay.Height / 30F);
                    numberBounds = RectangleF.FromLTRB(2 * center - right, level.Top, right, level.Bottom);
                }
                var textBounds = Rectangle.FromLTRB(status.Left, status.Top,
                    numberBounds.IsEmpty ? status.Right + Px(layout["titleRightExtension"]) : (int)numberBounds.Left - Px(3), status.Bottom);
                status.DrawTitle(graphics, textBounds);
                if (numberBounds.IsEmpty) level.DrawGlyph(graphics, level.Bounds);
                else mute.DrawCenteredNumber(graphics, numberBounds);
                replay.DrawGlyph(graphics, replay.Bounds);
                return;
            }
            graphics.TranslateTransform(volumeStrip.Left + slider.Left, volumeStrip.Top + slider.Top);
            slider.DrawTrack(graphics);
            graphics.TranslateTransform(mute.Left - slider.Left, mute.Top - slider.Top);
            mute.DrawValue(graphics);
        }
    }

    private Rectangle BackgroundBounds { get { return Rectangle.Inflate(ClientRectangle, -Px(layout.OutlineInset), -Px(layout.OutlineInset)); } }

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

    private void VerifyMenuPlacements(string screenshot = null)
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
            if (!opensDown && screenshot != null)
            {
                var readStop = (ToolStripMenuItem)widgetMenu.Items["readStop"];
                if (!widgetMenu.Font.Equals(menuFont) || !readStop.DropDown.Font.Equals(menuFont))
                    throw new InvalidOperationException("The menu and its submenu must share the Chinese UI font.");
                readStop.Select();
                SaveMenuPreview(widgetMenu, Path.ChangeExtension(screenshot, "menu.png"));
                readStop.ShowDropDown();
                if (!readStop.DropDown.Visible)
                    throw new InvalidOperationException("The read-stop submenu did not open.");
                ((ToolStripMenuItem)readStop.DropDownItems[1]).Select();
                SaveMenuPreview(readStop.DropDown, Path.ChangeExtension(screenshot, "submenu.png"));
            }
            widgetMenu.Close();
        }
        Location = original;
    }

    private static void SaveMenuPreview(ToolStripDropDown menu, string path)
    {
        using (var image = new Bitmap(menu.Width, menu.Height))
        {
            menu.DrawToBitmap(image, new Rectangle(Point.Empty, menu.Size));
            image.Save(path, ImageFormat.Png);
        }
    }

    private void VerifyPopupPlacement(Rectangle popup, Rectangle area, bool opensDown, string name)
    {
        int gap = Px(layout["menuGap"]);
        if (!(opensDown ? popup.Top == Bottom + gap : popup.Bottom == Top - gap) || !area.Contains(popup))
            throw new InvalidOperationException("Unexpected " + name + " popup position: " + popup);
    }

    private void VerifyTitleRendering(string screenshot)
    {
        using (var image = new Bitmap(Width, Height))
        {
            DrawWidgetFrame(image);
            var background = BackgroundBounds;
            var inner = Rectangle.Inflate(background, -1, -1);
            using (var preview = new Bitmap(background.Width, background.Height))
            {
                for (int y = 0; y < preview.Height; y++)
                {
                    for (int x = 0; x < preview.Width; x++)
                    {
                        int frameX = x + background.Left, frameY = y + background.Top;
                        int pixel = RoundedSurface.ComposePixel(image.GetPixel(frameX, frameY).ToArgb(),
                            background, inner, ClientRectangle, frameX, frameY,
                            OpacityByte(backgroundOpacity), OpacityByte(foregroundOpacity), false);
                        if (pixel != 0) preview.SetPixel(x, y, Color.FromArgb(pixel));
                    }
                }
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
        if (ClientSize != new Size(Px(180), Px(40)) ||
            background != Rectangle.Inflate(ClientRectangle, -Px(3), -Px(3)) ||
            face.Bounds != new Rectangle(Px(9), Px(9), Px(22), Px(22)) ||
            status.Bounds != new Rectangle(Px(37), Px(5), Px(115) - Px(37), Px(30)) ||
            level.Bounds != new Rectangle(Px(115), Px(5), Px(28), Px(30)) ||
            replay.Bounds != new Rectangle(Px(145), Px(5), Px(23), Px(30)))
            throw new InvalidOperationException("Reducing the margin moved or resized an original control.");
        var inner = Rectangle.Inflate(background, -1, -1);
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
                if ((RoundedSurface.ComposePixel(0, background, inner,
                    ClientRectangle, x, y, 204, 204, true) != 0) != RoundedSurface.ContainsHit(ClientRectangle, x, y))
                    throw new InvalidOperationException("The original widget hit area changed.");
    }

    private void VerifyLayoutSettings()
    {
        byte[] original = File.Exists(layoutPath) ? File.ReadAllBytes(layoutPath) : null;
        Point location = Location;
        Rectangle area = Screen.FromControl(this).WorkingArea;
        try
        {
            File.WriteAllText(layoutPath, "{\"margin\":5,\"volumeX\":111,\"volumeIconOffset\":1," +
                "\"replayX\":143,\"buttonOffsetY\":1,\"windowAnchor\":\"top-left\",\"screenMarginX\":7,\"screenMarginY\":9}");
            RefreshLayoutSettings();
            if (BackgroundBounds != Rectangle.Inflate(ClientRectangle, -Px(4), -Px(4)) ||
                level.Left != Px(111) || replay.Left != Px(143) || level.Top != Px(6) || level.GlyphOffset != 1 ||
                Location != new Point(area.Left + Px(7), area.Top + Px(9)))
                throw new InvalidOperationException("The edited layout was not applied correctly.");
            WidgetLayout valid = layout;
            File.WriteAllText(layoutPath, "{\"volumeX\":170}");
            RefreshLayoutSettings();
            if (layout != valid) throw new InvalidOperationException("Overlapping controls were accepted.");
            File.WriteAllText(layoutPath, "{\"margin\":");
            RefreshLayoutSettings();
            if (layout != valid) throw new InvalidOperationException("A partial write replaced the valid layout.");
        }
        finally
        {
            if (original == null) File.Delete(layoutPath);
            else File.WriteAllBytes(layoutPath, original);
            RefreshLayoutSettings();
            Location = location;
        }
        VerifyMarginGeometry();
    }

    private void VerifyOpacitySettings(string screenshot)
    {
        File.WriteAllText(backgroundOpacityPath, "35");
        File.WriteAllText(foregroundOpacityPath, "80");
        RefreshOpacity();
        if (backgroundOpacity != 35 || foregroundOpacity != 80)
            throw new InvalidOperationException("The background opacity setting was not applied independently.");
        VerifyTitleRendering(Path.ChangeExtension(screenshot, "background-opacity.png"));

        File.WriteAllText(backgroundOpacityPath, "80");
        File.WriteAllText(foregroundOpacityPath, "35");
        RefreshOpacity();
        if (backgroundOpacity != 80 || foregroundOpacity != 35)
            throw new InvalidOperationException("The foreground opacity setting was not applied independently.");
        VerifyTitleRendering(Path.ChangeExtension(screenshot, "foreground-opacity.png"));

        File.Delete(backgroundOpacityPath);
        File.WriteAllText(foregroundOpacityPath, "invalid");
        RefreshOpacity();
        if (backgroundOpacity != DefaultOpacity || foregroundOpacity != DefaultOpacity)
            throw new InvalidOperationException("Missing or invalid opacity settings must use the defaults.");
        File.Delete(foregroundOpacityPath);
    }

    private static void SendTestWheel(Control target, Point pointer, int delta)
    {
        int position = (pointer.Y << 16) | (pointer.X & 0xFFFF);
        SendMessage(target.Handle, 0x020A, new IntPtr(delta << 16), new IntPtr(position));
    }

    private void VerifyHoverWheel()
    {
        if (hoverWheel == null || !hoverWheel.Active)
            throw new InvalidOperationException("The Windows hover-wheel hook did not install.");
        var previous = Location;
        var area = Screen.FromControl(this).WorkingArea;
        Location = new Point(area.Left + Px(16), area.Top + Px(16));
        try
        {
            RenderFrame();
            var pointer = PointToScreen(new Point(Width / 2, Height / 2));
            if (QueueHoveredWheel(new Point(Left - 1, pointer.Y), 120))
                throw new InvalidOperationException("The hover wheel accepted a pointer outside the bar.");
            int volume = slider.Value;
            if (!QueueHoveredWheel(pointer, 120))
                throw new InvalidOperationException("The hover wheel did not recognize the native widget.");
            Application.DoEvents();
            if (slider.Value != volume + 5 || precisionOpen)
                throw new InvalidOperationException("The hover wheel did not adjust volume in place.");
            if (!QueueHoveredWheel(pointer, -120))
                throw new InvalidOperationException("The hover wheel did not accept downward movement.");
            Application.DoEvents();
            if (slider.Value != volume)
                throw new InvalidOperationException("The hover wheel did not lower the volume.");
        }
        finally { Location = previous; }
    }

    public void VerifyControls(string screenshot)
    {
        if (tray != null) throw new InvalidOperationException("The self-test created a system tray icon.");
        if (slider.Value != 64) throw new InvalidOperationException("Could not read starting volume.");
        Show();
        VerifyMarginGeometry();
        VerifyLayoutSettings();
        if (level.Cursor.Handle != Cursors.Default.Handle || slider.Cursor.Handle != Cursors.Default.Handle
            || mute.Cursor.Handle != Cursors.Default.Handle)
            throw new InvalidOperationException("The volume controls must keep the system pointer.");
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
        var handoff = (ToolStripMenuItem)widgetMenu.Items["handoffDelay"];
        var delays = new[] { 1600, 1200, 800 };
        RefreshHandoffMenu(handoff);
        if (handoff.DropDownItems.Count != delays.Length || !handoff.Text.Contains("1800"))
            throw new InvalidOperationException("The handoff menu has incorrect presets or default.");
        for (int i = 0; i < delays.Length; i++)
        {
            var choice = (ToolStripMenuItem)handoff.DropDownItems[i];
            if ((int)choice.Tag != delays[i])
                throw new InvalidOperationException("Unexpected handoff preset.");
            choice.PerformClick();
            RefreshHandoffMenu(handoff);
            if (!choice.Checked || ReadSetting("handoff-delay-ms.txt") != delays[i].ToString(CultureInfo.InvariantCulture))
                throw new InvalidOperationException("The selected handoff delay was not saved.");
        }
        VoiceVolume.WriteSetting(Path.Combine(voiceDirectory, "handoff-delay-ms.txt"), "950");
        RefreshHandoffMenu(handoff);
        if (!handoff.Text.Contains("950"))
            throw new InvalidOperationException("The handoff menu did not reflect the custom setting.");
        foreach (ToolStripMenuItem option in handoff.DropDownItems)
            if (option.Checked) throw new InvalidOperationException("A custom delay matched a preset.");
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
        SendTestWheel(level, inside, 120);
        if (slider.Value != 170 || stripStartVolume != 170 || !precisionOpen)
            throw new InvalidOperationException("The wheel did not adjust volume during a held gesture.");
        SendTestWheel(level, inside, -120);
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
        if (status.Text != AppDisplayName || slider.Visible || idleWidth != Px(180))
            throw new InvalidOperationException("The idle widget did not show its name in the fixed-width row.");
        SendMessage(level.Handle, 0x007B, level.Handle, new IntPtr(-1));
        if (!precisionOpen || !slider.Visible || Bounds != fixedBounds ||
            !Bounds.Contains(slider.RectangleToScreen(slider.ClientRectangle)) || slider.Right > mute.Left)
            throw new InvalidOperationException("The precision slider did not open inside the main bar.");
        SendTestWheel(slider, inside, 60);
        if (slider.Value != 165) throw new InvalidOperationException("A partial wheel step changed the volume.");
        var mutePoint = mute.PointToScreen(new Point(mute.Width / 2, mute.Height / 2));
        SendTestWheel(mute, mutePoint, 60);
        if (slider.Value != 170 || mute.Text != "170%" || !precisionOpen)
            throw new InvalidOperationException("Wheel input did not accumulate across the volume controls.");
        SendTestWheel(this, outside, 120);
        if (slider.Value != 170) throw new InvalidOperationException("Wheel input outside the widget changed the volume.");
        SendTestWheel(volumeStrip, inside, -120);
        if (slider.Value != 165) throw new InvalidOperationException("Scrolling down did not reduce the volume.");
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
        int idleVolume = slider.Value;
        SendTestWheel(status, inside, 120);
        if (slider.Value != idleVolume + 5 || precisionOpen || slider.Visible || status.Text != AppDisplayName)
            throw new InvalidOperationException("Wheel input on the title did not adjust volume in place.");
        var replayPoint = replay.PointToScreen(new Point(replay.Width / 2, replay.Height / 2));
        SendTestWheel(replay, replayPoint, -120);
        if (slider.Value != idleVolume || !SaveLevel() || store.Read() != idleVolume)
            throw new InvalidOperationException("Scrolling over replay did not reduce and save the volume.");
        SendTestWheel(this, outside, 120);
        if (slider.Value != idleVolume)
            throw new InvalidOperationException("Wheel input outside the idle widget changed the volume.");
        VerifyHoverWheel();
        SendTestWheel(status, inside, 120);
        SendTestWheel(status, inside, -120);
        if (volumeFeedbackUntil <= Stopwatch.GetTimestamp() || status.Text != AppDisplayName)
            throw new InvalidOperationException("The idle wheel action did not show its volume feedback.");
        VerifyTitleRendering(Path.ChangeExtension(screenshot, "wheel-volume.png"));
        CheckVolumePointer(inside);
        if (volumeFeedbackUntil == 0)
            throw new InvalidOperationException("The wheel feedback vanished while the pointer was in the bar.");
        CheckVolumePointer(outside);
        if (volumeFeedbackUntil != 0 || slider.Value != idleVolume)
            throw new InvalidOperationException("Leaving the bar did not clear the wheel feedback without changing volume.");
        VerifyTitleRendering(Path.ChangeExtension(screenshot, "wheel-speaker.png"));
        slider.Value = 35;
        SendTestWheel(status, inside, 120);
        VerifyTitleRendering(Path.ChangeExtension(screenshot, "wheel-40.png"));
        slider.Value = 195;
        SendTestWheel(status, inside, 120);
        VerifyTitleRendering(Path.ChangeExtension(screenshot, "wheel-200.png"));
        CheckVolumePointer(outside);
        slider.Value = idleVolume;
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
        ToggleMute();
        VerifyTitleRendering(Path.ChangeExtension(screenshot, "muted.png"));
        ToggleMute();
        VerifyOpacitySettings(screenshot);
        VerifyMenuPlacements(screenshot);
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

internal sealed class HoverWheelHook
{
    private const int LowLevelMouse = 14;
    private const int MouseWheel = 0x020A;
    private const uint RootWindow = 2;
    private static readonly IntPtr Handled = new IntPtr(1);
    private readonly HookProcedure procedure;
    private readonly Func<Point, int, bool> acceptWheel;
    private IntPtr hook;

    public HoverWheelHook(Func<Point, int, bool> acceptWheel)
    {
        this.acceptWheel = acceptWheel;
        procedure = ProcessInput;
    }

    public bool Active { get { return hook != IntPtr.Zero; } }

    public void Start()
    {
        if (!Active) hook = SetWindowsHookEx(LowLevelMouse, procedure, GetModuleHandle(null), 0);
    }

    public void Stop()
    {
        if (!Active) return;
        UnhookWindowsHookEx(hook);
        hook = IntPtr.Zero;
    }

    private IntPtr ProcessInput(int code, IntPtr message, IntPtr data)
    {
        if (code == 0 && message.ToInt64() == MouseWheel)
        {
            // The first three fields of MSLLHOOKSTRUCT are x, y and mouseData.
            var point = new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4));
            int delta = unchecked((short)(Marshal.ReadInt32(data, 8) >> 16));
            try
            {
                if (delta != 0 && acceptWheel(point, delta)) return Handled;
            }
            catch (InvalidOperationException) { /* The window was closed while queuing the adjustment. */ }
        }
        return CallNextHookEx(hook, code, message, data);
    }

    public static bool IsOverWindow(Point point, IntPtr owner)
    {
        IntPtr hit = WindowFromPoint(point);
        return hit != IntPtr.Zero && GetAncestor(hit, RootWindow) == owner;
    }

    private delegate IntPtr HookProcedure(int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SetWindowsHookEx(int kind, HookProcedure callback, IntPtr module, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string module);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
}

internal sealed class SessionTitleLabel : Label
{
    protected override void OnPaint(PaintEventArgs e)
    {
        DrawTitle(e.Graphics, ClientRectangle);
    }

    internal void DrawTitle(Graphics graphics, Rectangle bounds)
    {
        TextRenderingHint previous = graphics.TextRenderingHint;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using (var format = new StringFormat(StringFormat.GenericTypographic) {
            FormatFlags = StringFormatFlags.NoWrap,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
        })
        using (var brush = new SolidBrush(ForeColor))
            graphics.DrawString(Text, Font, brush, bounds, format);
        graphics.TextRenderingHint = previous;
    }
}

internal sealed class VolumeButton : Button
{
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        DrawValue(e.Graphics);
    }

    internal void DrawValue(Graphics graphics)
    {
        DrawNumber(graphics, ClientRectangle);
        if (Focused && ShowFocusCues)
        {
            float center = Width / 2F;
            float y = Height * .8F;
            using (var pen = new Pen(Color.FromArgb(140, ForeColor), Math.Max(1F, Height / 28F)))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.DrawLine(pen, center - Height / 9F, y, center + Height / 9F, y);
            }
        }
    }

    private void DrawNumber(Graphics graphics, RectangleF bounds)
    {
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using (var format = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
        using (var brush = new SolidBrush(ForeColor))
            graphics.DrawString(Text, Font, brush, bounds, format);
    }

    internal void DrawCenteredNumber(Graphics graphics, RectangleF bounds)
    {
        int width = Math.Max(1, (int)Math.Ceiling(Font.Size * (Text.Length + 1)));
        int height = Math.Max(1, (int)Math.Ceiling(bounds.Height));
        using (var number = new Bitmap(width, height))
        {
            using (var raster = Graphics.FromImage(number))
                DrawNumber(raster, new RectangleF(0, 0, width, height));
            int left = width, top = height, right = 0, bottom = 0;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    if (number.GetPixel(x, y).A == 0) continue;
                    left = Math.Min(left, x);
                    top = Math.Min(top, y);
                    right = Math.Max(right, x + 1);
                    bottom = Math.Max(bottom, y + 1);
                }
            }
            if (right <= left || bottom <= top) return;
            var ink = Rectangle.FromLTRB(left, top, right, bottom);
            float fittedWidth = Math.Min(ink.Width, bounds.Width);
            var destination = new RectangleF(bounds.Left + (bounds.Width - fittedWidth) / 2F,
                bounds.Top + (bounds.Height - ink.Height) / 2F, fittedWidth, ink.Height);
            GraphicsState state = graphics.Save();
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(number, destination, ink, GraphicsUnit.Pixel);
            graphics.Restore(state);
        }
    }
}

internal static class RoundedSurface
{
    private const int EdgeSamples = 8;
    private const int FullCoverage = EdgeSamples * EdgeSamples;

    internal static bool ContainsHit(Rectangle bounds, int x, int y)
    {
        if (!bounds.Contains(x, y)) return false;
        double radius = Math.Min(bounds.Width, bounds.Height) / 2.0;
        double dx = Math.Max(0, radius - Math.Min(x - bounds.Left + .5, bounds.Right - x - .5));
        double dy = Math.Max(0, radius - Math.Min(y - bounds.Top + .5, bounds.Bottom - y - .5));
        double hitRadius = radius + .5 - .5 / 255;
        return dx * dx + dy * dy < hitRadius * hitRadius;
    }

    private static int PillCoverage(Rectangle bounds, int x, int y)
    {
        if (!bounds.Contains(x, y)) return 0;
        double radius = bounds.Height / 2.0;
        double leftCenter = bounds.Left + radius, rightCenter = bounds.Right - radius;
        double centerY = bounds.Top + radius;
        double dx = Math.Max(0, Math.Max(leftCenter - x - .5, x + .5 - rightCenter));
        if (x >= leftCenter && x + 1 <= rightCenter) return FullCoverage;
        double dy = y + .5 - centerY;
        double distanceSquared = dx * dx + dy * dy;
        const double halfDiagonal = .7071067811865476;
        double insideRadius = Math.Max(0, radius - halfDiagonal);
        double outsideRadius = radius + halfDiagonal;
        if (distanceSquared <= insideRadius * insideRadius) return FullCoverage;
        if (distanceSquared >= outsideRadius * outsideRadius) return 0;

        int count = 0;
        for (int column = 0; column < EdgeSamples; column++)
        {
            double sampleX = x + (column + .5) / EdgeSamples;
            double offsetX = Math.Max(0, Math.Max(leftCenter - sampleX, sampleX - rightCenter));
            double limit = radius * radius - offsetX * offsetX;
            for (int row = 0; row < EdgeSamples; row++)
            {
                double offsetY = y + (row + .5) / EdgeSamples - centerY;
                if (offsetY * offsetY <= limit) count++;
            }
        }
        return count;
    }

    internal static int ComposePixel(int foreground, Rectangle outer, Rectangle inner, Rectangle hitArea,
        int x, int y, byte backgroundOpacity, byte foregroundOpacity, bool preserveHit)
    {
        int coverage = PillCoverage(outer, x, y);
        if (coverage == 0)
            return preserveHit && ContainsHit(hitArea, x, y) ? 1 << 24 : 0;

        // Compose the foreground over the background after applying each layer's own opacity.
        int foregroundAlpha = ((int)((uint)foreground >> 24) * foregroundOpacity + 127) / 255;
        int foregroundWeight = foregroundAlpha * 255;
        int backgroundAlpha = (coverage * backgroundOpacity + FullCoverage / 2) / FullCoverage;
        int backgroundWeight = backgroundAlpha * (255 - foregroundAlpha);
        int weight = foregroundWeight + backgroundWeight;
        if (weight == 0) return preserveHit ? 1 << 24 : 0;
        int alpha = (weight + 127) / 255;
        int fill = Math.Min(coverage, PillCoverage(inner, x, y));
        int outlineWeight = backgroundWeight * (coverage - fill) / coverage;
        if (foregroundWeight == 0 && outlineWeight == 0) return alpha << 24;
        int red = (((foreground >> 16) & 255) * foregroundWeight + PetTheme.Border.R * outlineWeight) / weight;
        int green = (((foreground >> 8) & 255) * foregroundWeight + PetTheme.Border.G * outlineWeight) / weight;
        int blue = ((foreground & 255) * foregroundWeight + PetTheme.Border.B * outlineWeight) / weight;
        return (alpha << 24) | (red << 16) | (green << 8) | blue;
    }

    public static bool Present(IntPtr window, Bitmap frame, Rectangle background, byte backgroundOpacity, byte foregroundOpacity)
    {
        int width = frame.Width, height = frame.Height;
        var hitArea = new Rectangle(0, 0, width, height);
        var inner = Rectangle.Inflate(background, -1, -1);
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
                int rgb = ComposePixel(pixels[index], background, inner, hitArea, x, y,
                    backgroundOpacity, foregroundOpacity, true);
                int alpha = (int)((uint)rgb >> 24);
                if (alpha == 255)
                {
                    pixels[index] = rgb;
                    continue;
                }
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
            var blend = new Blend { Opacity = 255, Format = 1 };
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
    public static readonly Color HoverIcon = Color.FromArgb(245, 238, 255);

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

internal sealed class PetMenuRenderer : ToolStripProfessionalRenderer
{
    public PetMenuRenderer() : base(new MenuColors()) { RoundedEdges = false; }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        using (var fill = new SolidBrush(ColorTable.ToolStripDropDownBackground))
            e.Graphics.FillRectangle(fill, e.AffectedBounds);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? PetTheme.Text : PetTheme.Secondary;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        if (e.Direction != ArrowDirection.Right && e.Direction != ArrowDirection.Left)
        {
            e.ArrowColor = PetTheme.Secondary;
            base.OnRenderArrow(e);
            return;
        }

        Rectangle bounds = e.ArrowRectangle;
        float scale = e.Item.Height / 20F;
        float halfWidth = 2F * scale * (e.Direction == ArrowDirection.Right ? 1 : -1);
        float halfHeight = 3.5F * scale;
        float x = bounds.Left + bounds.Width / 2F;
        float y = bounds.Top + bounds.Height / 2F;
        GraphicsState state = e.Graphics.Save();
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var pen = new Pen(e.Item.Selected ? PetTheme.Accent : PetTheme.Secondary, 1.25F * scale))
        {
            pen.StartCap = pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            e.Graphics.DrawLines(pen, new[] {
                new PointF(x - halfWidth, y - halfHeight),
                new PointF(x + halfWidth, y),
                new PointF(x - halfWidth, y + halfHeight)
            });
        }
        e.Graphics.Restore(state);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        Rectangle bounds = e.ImageRectangle;
        using (var pen = new Pen(PetTheme.Accent, Math.Max(1.5F, bounds.Width / 9F)))
        {
            pen.StartCap = pen.EndCap = LineCap.Round;
            SmoothingMode previous = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawLines(pen, new[] {
                new PointF(bounds.Left + bounds.Width * .24F, bounds.Top + bounds.Height * .52F),
                new PointF(bounds.Left + bounds.Width * .43F, bounds.Top + bounds.Height * .69F),
                new PointF(bounds.Left + bounds.Width * .77F, bounds.Top + bounds.Height * .32F)
            });
            e.Graphics.SmoothingMode = previous;
        }
    }

    private sealed class MenuColors : ProfessionalColorTable
    {
        private static readonly Color selected = Color.FromArgb(46, 42, 62);
        public override Color ToolStripDropDownBackground { get { return Color.FromArgb(24, 24, 28); } }
        public override Color MenuBorder { get { return PetTheme.Border; } }
        public override Color MenuItemBorder { get { return selected; } }
        public override Color MenuItemSelected { get { return selected; } }
        public override Color MenuItemSelectedGradientBegin { get { return selected; } }
        public override Color MenuItemSelectedGradientEnd { get { return selected; } }
        public override Color MenuItemPressedGradientBegin { get { return selected; } }
        public override Color MenuItemPressedGradientMiddle { get { return selected; } }
        public override Color MenuItemPressedGradientEnd { get { return selected; } }
        public override Color SeparatorDark { get { return PetTheme.Border; } }
        public override Color SeparatorLight { get { return PetTheme.Border; } }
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
        DrawTrack(e.Graphics);
    }

    internal void DrawTrack(Graphics g)
    {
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
        if (Focused && ShowFocusCues)
        {
            using (var pen = new Pen(PetTheme.Accent) { DashStyle = DashStyle.Dot })
                g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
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
    internal int GlyphOffset { get; set; }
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
        DrawGlyph(g, ClientRectangle);
    }

    internal void DrawGlyph(Graphics g, Rectangle bounds)
    {
        GraphicsState state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TranslateTransform(GlyphOriginX(bounds), bounds.Top + bounds.Height * .5F);
        float scale = bounds.Height / 30F;
        g.ScaleTransform(scale, scale);
        bool highlighted = Enabled && hover;
        Color iconColor = Enabled ? (highlighted ? PetTheme.HoverIcon : PetTheme.Secondary) : PetTheme.Border;
        using (var pen = new Pen(iconColor, 1.35F))
        {
            pen.StartCap = pen.EndCap = LineCap.Round;
            if (Action == PetAction.Volume)
                DrawVolume(g, pen);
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

    internal float GlyphOriginX(Rectangle bounds)
    {
        return bounds.Left + bounds.Width * .5F + GlyphOffset * (bounds.Height / 30F);
    }

    private void DrawVolume(Graphics g, Pen pen)
    {
        if (Muted && DrawWindowsMute(g, pen.Color)) return;

        g.DrawPolygon(pen, new[] { new PointF(-5, -1.8F), new PointF(-2.7F, -1.8F),
            new PointF(.3F, -4.5F), new PointF(.3F, 4.5F), new PointF(-2.7F, 1.8F), new PointF(-5, 1.8F) });
        if (Muted)
        {
            g.DrawLine(pen, 2.7F, -1.5F, 5.7F, 1.5F);
            g.DrawLine(pen, 2.7F, 1.5F, 5.7F, -1.5F);
            return;
        }
        g.DrawArc(pen, -.8F, -3, 5, 6, -48, 96);
        g.DrawArc(pen, -2, -4.7F, 9, 9.4F, -46, 92);
    }

    private static bool DrawWindowsMute(Graphics g, Color color)
    {
        const string familyName = "Segoe MDL2 Assets";
        using (var font = new Font(familyName, 16F))
        {
            if (!string.Equals(font.Name, familyName, StringComparison.OrdinalIgnoreCase)) return false;
            using (var family = font.FontFamily)
            using (var icon = new GraphicsPath())
            using (var transform = new Matrix())
            using (var brush = new SolidBrush(color))
            {
                icon.AddString("\uE74F", family, (int)FontStyle.Regular, 16F, PointF.Empty, StringFormat.GenericTypographic);
                RectangleF ink = icon.GetBounds();
                if (ink.Width <= 0 || ink.Height <= 0) return false;
                float ratio = Math.Min(13F / ink.Width, 11F / ink.Height);
                transform.Translate(1F, 0F);
                transform.Scale(ratio, ratio);
                transform.Translate(-ink.Left - ink.Width / 2F, -ink.Top - ink.Height / 2F);
                icon.Transform(transform);
                g.FillPath(brush, icon);
            }
        }
        return true;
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
        Cursor = Cursors.Default;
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
        DrawFace(e.Graphics, ClientRectangle);
    }

    internal void DrawFace(Graphics g, Rectangle bounds)
    {
        GraphicsState state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TranslateTransform(bounds.Left, bounds.Top);
        g.ScaleTransform(bounds.Width / 22F, bounds.Height / 22F);
        DrawWave(g, Muted);
        g.Restore(state);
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
