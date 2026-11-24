using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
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
        {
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
                using (var pet = new PetWindow(Path.Combine(directory, "volume.txt"), activate))
                    Application.Run(pet);
            }
            finally { mutex.ReleaseMutex(); }
        }
        return 0;
    }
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
    private readonly VoiceVolume store;
    private readonly VolumeSlider slider;
    private readonly Button level;
    private readonly Label status;
    private readonly PetButton replay;
    private readonly PetFace face;
    private readonly System.Windows.Forms.Timer saveTimer;
    private readonly string voiceDirectory;
    private readonly string lastAnnouncement;
    private Process replayProcess;
    private int previousVolume = 70;

    public PetWindow(string path, EventWaitHandle activate = null)
    {
        store = new VoiceVolume(path);
        voiceDirectory = Path.GetDirectoryName(path);
        lastAnnouncement = Path.Combine(voiceDirectory, "last-announcement.wav");
        Text = "语音精灵";
        Font = new Font("Microsoft YaHei UI", 9F);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.None;
        BackColor = PetTheme.Surface;
        ClientSize = new Size(285, 42);
        StartPosition = FormStartPosition.Manual;
        Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.Right - Width - 20, area.Bottom - Height - 20);
        TopMost = true;
        ShowIcon = false;

        face = new PetFace { Bounds = new Rectangle(9, 8, 26, 26), AccessibleName = "语音精灵" };
        status = new Label { Text = "语音精灵", ForeColor = PetTheme.Text, TextAlign = ContentAlignment.MiddleLeft,
            Bounds = new Rectangle(41, 8, 67, 26) };
        slider = new VolumeSlider { Bounds = new Rectangle(118, 8, 75, 26), AccessibleName = "播报音量", TabIndex = 0 };
        level = new Button { ForeColor = PetTheme.Accent, BackColor = PetTheme.Surface, UseVisualStyleBackColor = false,
            FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand, Font = new Font("Segoe UI", 9F, FontStyle.Bold),
            Bounds = new Rectangle(192, 8, 47, 26), TabIndex = 1 };
        level.FlatAppearance.BorderSize = 0;
        level.FlatAppearance.MouseOverBackColor = Color.FromArgb(20, 20, 25);
        level.FlatAppearance.MouseDownBackColor = PetTheme.Border;
        replay = new PetButton(PetAction.Replay, "重放上一条播报") { Bounds = new Rectangle(240, 8, 22, 26), TabIndex = 2 };
        var close = new PetButton(PetAction.Close, "关闭桌面精灵") { Bounds = new Rectangle(263, 8, 16, 26), TabIndex = 3 };
        close.Click += delegate { Close(); };
        replay.Click += delegate { ReplayLast(); };
        var hints = new ToolTip();
        hints.SetToolTip(slider, "播报音量");
        hints.SetToolTip(level, "点击音量切换静音");
        hints.SetToolTip(replay, "重放上一条播报");
        hints.SetToolTip(close, "关闭桌面精灵");

        Controls.AddRange(new Control[] { face, status, close, level, slider, replay });
        foreach (Control handle in new Control[] { this, face, status }) handle.MouseDown += BeginDrag;

        try { slider.Value = store.Read(); }
        catch (IOException) { slider.Value = 100; status.Text = "读取失败"; }
        catch (UnauthorizedAccessException) { slider.Value = 100; status.Text = "读取失败"; }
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
        level.Click += delegate {
            slider.Value = slider.Value == 0 ? previousVolume : 0;
            SaveLevel();
        };
        FormClosing += delegate { if (saveTimer.Enabled) SaveLevel(); };
        var refresh = new System.Windows.Forms.Timer { Interval = 250 };
        refresh.Tick += delegate {
            RefreshReplay();
            if (activate != null && activate.WaitOne(0)) {
                WindowState = FormWindowState.Normal;
                Activate();
                BringToFront();
            }
        };
        FormClosed += delegate {
            saveTimer.Dispose();
            refresh.Dispose();
            hints.Dispose();
            if (replayProcess != null) replayProcess.Dispose();
        };
        refresh.Start();
    }

    private void UpdateLevel()
    {
        level.Text = slider.Value + "%";
        level.ForeColor = slider.Value == 0 ? PetTheme.Text : PetTheme.Accent;
        level.AccessibleName = slider.Value == 0 ? "恢复播报" : "播报音量 " + level.Text + "，点击静音";
        face.Muted = slider.Value == 0;
        face.Invalidate();
        RefreshReplay();
    }

    private string LevelStatus()
    {
        if (slider.Value == 0) return "已静音";
        return replayProcess != null ? "重放中…" : "语音精灵";
    }

    private bool SaveLevel()
    {
        saveTimer.Stop();
        try
        {
            store.Write(slider.Value);
            status.Text = LevelStatus();
            return true;
        }
        catch (IOException) { status.Text = "保存失败"; }
        catch (UnauthorizedAccessException) { status.Text = "保存失败"; }
        return false;
    }

    private void ReplayLast()
    {
        if (replayProcess != null || slider.Value == 0 || !File.Exists(lastAnnouncement)) return;
        if (saveTimer.Enabled && !SaveLevel()) return;

        string notifier = Path.Combine(voiceDirectory, "notify.cjs");
        try
        {
            string node = "node.exe";
            string nodeSetting = Path.Combine(voiceDirectory, "node-path.txt");
            if (File.Exists(nodeSetting))
            {
                string configured = File.ReadAllText(nodeSetting).Trim();
                if (File.Exists(configured)) node = configured;
            }
            replayProcess = Process.Start(new ProcessStartInfo(node, "\"" + notifier + "\" --replay") {
                UseShellExecute = false, CreateNoWindow = true
            });
            status.Text = "重放中…";
            RefreshReplay();
        }
        catch (System.ComponentModel.Win32Exception) { status.Text = "重放失败"; }
        catch (IOException) { status.Text = "重放失败"; }
    }

    private void RefreshReplay()
    {
        if (replayProcess != null && replayProcess.HasExited)
        {
            bool played = replayProcess.ExitCode == 0;
            replayProcess.Dispose();
            replayProcess = null;
            status.Text = played ? LevelStatus() : "重放失败";
        }
        replay.Enabled = replayProcess == null && slider.Value > 0 && File.Exists(lastAnnouncement);
    }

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
        using (var border = PetTheme.Round(new RectangleF(.5F, .5F, Width - 1, Height - 1), Height / 3F))
        using (var outline = new Pen(PetTheme.Border))
        {
            e.Graphics.DrawPath(outline, border);
            float separator = slider.Left - 5;
            e.Graphics.DrawLine(outline, separator, Height * .27F, separator, Height * .73F);
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width <= 0 || Height <= 0) return;
        using (var shape = PetTheme.Round(new RectangleF(0, 0, Width, Height), Height / 3F))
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
        if (store.Read() != 165 || level.Text != "165%") throw new InvalidOperationException("Slider did not save.");
        level.PerformClick();
        if (store.Read() != 0 || level.Text != "0%" || replay.Enabled) throw new InvalidOperationException("Mute did not save.");
        level.PerformClick();
        if (store.Read() != 165) throw new InvalidOperationException("Unmute did not restore volume.");
        using (var image = new Bitmap(Width, Height))
        {
            DrawToBitmap(image, new Rectangle(0, 0, Width, Height));
            image.Save(screenshot, System.Drawing.Imaging.ImageFormat.Png);
        }
        Close();
    }
}

internal static class PetTheme
{
    public static readonly Color Surface = Color.Black;
    public static readonly Color Border = Color.FromArgb(61, 62, 73);
    public static readonly Color Text = Color.FromArgb(234, 239, 252);
    public static readonly Color Accent = Color.FromArgb(167, 178, 255);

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
        float y = Height / 2F, thickness = Math.Max(3, Height / 7F);
        float knob = PaddingX + (Width - PaddingX * 2) * volume / VoiceVolume.Maximum;
        using (var track = new Pen(PetTheme.Border, thickness))
        using (var fill = new Pen(PetTheme.Accent, thickness))
        using (var thumb = new SolidBrush(PetTheme.Text))
        {
            track.StartCap = track.EndCap = fill.StartCap = fill.EndCap = LineCap.Round;
            g.DrawLine(track, PaddingX, y, Width - PaddingX, y);
            if (volume > 0) g.DrawLine(fill, PaddingX, y, knob, y);
            g.FillEllipse(thumb, knob - thickness, y - thickness, thickness * 2, thickness * 2);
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

internal enum PetAction { Replay, Close }

internal sealed class PetButton : Button
{
    private readonly PetAction action;
    private bool hover;
    public PetButton(PetAction action, string name)
    {
        this.action = action;
        AccessibleName = name;
        Cursor = Cursors.Hand;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(PetTheme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (hover || Focused && ShowFocusCues)
        {
            using (var fill = new SolidBrush(PetTheme.Border))
            using (var shape = PetTheme.Round(ClientRectangle, 5)) g.FillPath(fill, shape);
        }
        g.TranslateTransform(Width * .5F, Height * .5F);
        float scale = Height / 26F;
        g.ScaleTransform(scale, scale);
        using (var pen = new Pen(Enabled ? PetTheme.Text : PetTheme.Border, 1.4F))
        {
            pen.StartCap = pen.EndCap = LineCap.Round;
            if (action == PetAction.Close)
            {
                g.DrawLine(pen, -3, -3, 3, 3);
                g.DrawLine(pen, -3, 3, 3, -3);
            }
            else
            {
                g.DrawArc(pen, -5.5F, -5, 10, 10, -135, 290);
                g.DrawLines(pen, new[] { new PointF(-6, -5), new PointF(-5.5F, -1), new PointF(-1.5F, -1.5F) });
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
        g.ScaleTransform(Width / 26F, Height / 26F);
        var disk = new RectangleF(0, 0, 25, 25);
        using (var color = new LinearGradientBrush(disk, Color.FromArgb(91, 72, 214), Color.FromArgb(37, 108, 168), 45))
        using (var line = new Pen(PetTheme.Text, 1.5F))
        {
            g.FillEllipse(color, disk);
            line.StartCap = line.EndCap = LineCap.Round;
            float[] bars = Muted ? new[] { 1F, 1F, 1F, 1F, 1F } : new[] { 1.5F, 3.5F, 5.5F, 3.5F, 1.5F };
            for (int i = 0; i < bars.Length; i++) g.DrawLine(line, 6.5F + i * 3, 12.5F - bars[i], 6.5F + i * 3, 12.5F + bars[i]);
        }
    }
}
