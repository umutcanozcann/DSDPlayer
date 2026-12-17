using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DSDPlayer;

sealed class MainForm : Form
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr h, string? app, string? id);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

    public const string PipeName = "DSDPlayer_r1_pipe";

    static readonly Color Bg = Color.FromArgb(24, 26, 32);
    static readonly Color Panel2 = Color.FromArgb(32, 35, 43);
    static readonly Color ListBg = Color.FromArgb(28, 30, 37);
    static readonly Color Fore = Color.FromArgb(226, 228, 234);
    static readonly Color Dim = Color.FromArgb(150, 156, 170);
    static readonly Color Accent = Color.FromArgb(94, 196, 160);
    static readonly Color ErrorColor = Color.FromArgb(240, 120, 110);

    const string GPrev = "", GPlay = "", GPause = "", GStop = "", GNext = "";

    readonly Label _title, _sub, _format, _pos, _dur;
    readonly SeekBar _seek;
    readonly Button _prev, _play, _stop, _next, _add, _clear;
    readonly ListView _list;
    readonly ToolStripStatusLabel _msg, _info;
    readonly System.Windows.Forms.Timer _timer;
    readonly string[] _startArgs;
    readonly Font _boldFont;

    int _shown = -2, _highlight = -1;
    bool _shownPlaying, _shownPaused, _inAlert;

    public MainForm(string[] args)
    {
        _startArgs = args;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "DSD Player";
        Font = new Font("Segoe UI", 9.75f);
        _boldFont = new Font(Font, FontStyle.Bold);
        BackColor = Bg;
        ForeColor = Fore;
        ClientSize = new Size(860, 560);
        MinimumSize = new Size(560, 380);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        AllowDrop = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        // --- Üst bilgi ---
        var header = new Panel { Dock = DockStyle.Top, Height = 104, Padding = new Padding(20, 14, 20, 6), BackColor = Bg };
        _format = MakeLabel(new Font("Segoe UI", 9f), Accent, 22);
        _sub = MakeLabel(new Font("Segoe UI", 10.5f), Dim, 26);
        _title = MakeLabel(new Font("Segoe UI Semibold", 17f), Fore, 38);
        header.Controls.Add(_format);
        header.Controls.Add(_sub);
        header.Controls.Add(_title);

        // --- İlerleme ---
        var seekRow = new TableLayoutPanel { Dock = DockStyle.Top, Height = 34, ColumnCount = 3, RowCount = 1, BackColor = Bg, Padding = new Padding(14, 0, 14, 0) };
        seekRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64));
        seekRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        seekRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64));
        _pos = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Dim, Text = "--:--" };
        _dur = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, ForeColor = Dim, Text = "--:--" };
        _seek = new SeekBar { Dock = DockStyle.Fill, Enabled = false, FillColor = Accent };
        _seek.Seeked += v =>
        {
            int cur = Player.CurTrack;
            var t = Player.Tracks;
            if (Player.Playing && cur >= 0 && cur < t.Length) Player.Send(new Command(CmdKind.SeekTo, cur, v * t[cur].Seconds));
        };
        seekRow.Controls.Add(_pos, 0, 0);
        seekRow.Controls.Add(_seek, 1, 0);
        seekRow.Controls.Add(_dur, 2, 0);

        // --- Düğmeler ---
        var buttons = new TableLayoutPanel { Dock = DockStyle.Top, Height = 58, ColumnCount = 2, RowCount = 1, BackColor = Bg, Padding = new Padding(14, 2, 14, 10) };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        buttons.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var left = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Bg, Margin = Padding.Empty };
        var right = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Bg, Margin = Padding.Empty, Anchor = AnchorStyles.Top | AnchorStyles.Right };
        _prev = IconButton(GPrev, "Previous (P)");
        _play = IconButton(GPlay, "Play / Pause (Space)", big: true);
        _stop = IconButton(GStop, "Stop");
        _next = IconButton(GNext, "Next (N)");
        _add = TextButton("Add…", "Add a file or folder (Ctrl+O)");
        _clear = TextButton("Clear", "Clear the list");
        left.Controls.AddRange(new Control[] { _prev, _play, _stop, _next });
        right.Controls.AddRange(new Control[] { _add, _clear });
        buttons.Controls.Add(left, 0, 0);
        buttons.Controls.Add(right, 1, 0);

        _prev.Click += (_, _) => { if (Player.Playing) Player.Send(new Command(CmdKind.Prev)); };
        _next.Click += (_, _) => { if (Player.Playing) Player.Send(new Command(CmdKind.Next)); };
        _stop.Click += (_, _) => { if (Player.Playing) Player.Send(new Command(CmdKind.Stop)); };
        _play.Click += (_, _) => PlayPause();
        _add.Click += (_, _) => AddDialog();
        _clear.Click += (_, _) => ClearList();

        // --- Liste ---
        _list = new ListView
        {
            Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = true,
            BorderStyle = BorderStyle.None, BackColor = ListBg, ForeColor = Fore, OwnerDraw = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable, AllowDrop = true
        };
        _list.Columns.Add("#", 44, HorizontalAlignment.Right);
        _list.Columns.Add("Title", 300);
        _list.Columns.Add("Artist", 160);
        _list.Columns.Add("Album", 160);
        _list.Columns.Add("Format", 76);
        _list.Columns.Add("Length", 64, HorizontalAlignment.Right);
        _list.DrawColumnHeader += DrawHeader;
        _list.DrawItem += (_, e) => e.DrawDefault = true;
        _list.DrawSubItem += (_, e) => e.DrawDefault = true;
        _list.ItemActivate += (_, _) => { if (_list.SelectedIndices.Count > 0) Player.Send(new Command(CmdKind.Play, _list.SelectedIndices[0])); };
        _list.Resize += (_, _) => FitColumns();
        _list.DragEnter += OnDragEnterAny;
        _list.DragDrop += OnDragDropAny;
        _list.HandleCreated += (_, _) =>
        {
            SetWindowTheme(_list.Handle, "DarkMode_Explorer", null);
            IntPtr hdr = SendMessage(_list.Handle, 0x101F /*LVM_GETHEADER*/, IntPtr.Zero, IntPtr.Zero);
            if (hdr != IntPtr.Zero) SetWindowTheme(hdr, "DarkMode_ItemsView", null);
        };

        // --- Durum çubuğu ---
        var status = new StatusStrip { SizingGrip = false, BackColor = Panel2, Renderer = new ToolStripProfessionalRenderer(new DarkStripColors()) };
        _msg = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Dim, Text = "" };
        _info = new ToolStripStatusLabel { ForeColor = Dim };
        status.Items.Add(_msg);
        status.Items.Add(_info);

        Controls.Add(_list);
        Controls.Add(buttons);
        Controls.Add(seekRow);
        Controls.Add(header);
        Controls.Add(status);

        DragEnter += OnDragEnterAny;
        DragDrop += OnDragDropAny;

        _timer = new System.Windows.Forms.Timer { Interval = 100 };
        _timer.Tick += (_, _) => Tick();

        ResumeLayout(true);
        ShowIdle();
    }

    static Label MakeLabel(Font f, Color c, int h) => new()
    {
        Dock = DockStyle.Top, Height = h, AutoSize = false, AutoEllipsis = true, Font = f, ForeColor = c,
        TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false
    };

    Button IconButton(string glyph, string tip, bool big = false)
    {
        var b = new Button
        {
            Text = glyph, Font = new Font("Segoe MDL2 Assets", big ? 16f : 12f), Size = new Size(big ? 52 : 44, 44),
            FlatStyle = FlatStyle.Flat, BackColor = big ? Accent : Panel2, ForeColor = big ? Bg : Fore,
            Margin = new Padding(0, 0, 8, 0), Cursor = Cursors.Hand, UseMnemonic = false, TabStop = false
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = big ? Color.FromArgb(120, 214, 180) : Color.FromArgb(48, 52, 63);
        b.FlatAppearance.MouseDownBackColor = big ? Color.FromArgb(76, 170, 138) : Color.FromArgb(60, 65, 78);
        new ToolTip().SetToolTip(b, tip);
        return b;
    }

    Button TextButton(string text, string tip)
    {
        var b = new Button
        {
            Text = text, AutoSize = false, Size = new Size(TextRenderer.MeasureText(text, Font).Width + 28, 44), FlatStyle = FlatStyle.Flat,
            BackColor = Panel2, ForeColor = Fore, Margin = new Padding(8, 0, 0, 0), Cursor = Cursors.Hand, TabStop = false
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(48, 52, 63);
        new ToolTip().SetToolTip(b, tip);
        return b;
    }

    void DrawHeader(object? sender, DrawListViewColumnHeaderEventArgs e)
    {
        using (var b = new SolidBrush(Panel2)) e.Graphics.FillRectangle(b, e.Bounds);
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine |
                    (e.Header!.TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : TextFormatFlags.Left);
        TextRenderer.DrawText(e.Graphics, e.Header.Text, _list.Font, Rectangle.Inflate(e.Bounds, -6, 0), Dim, flags);
    }

    void FitColumns()
    {
        if (_list.Columns.Count < 6) return;
        int others = 0;
        for (int i = 0; i < _list.Columns.Count; i++) if (i != 1) others += _list.Columns[i].Width;
        // Dikey kaydırma çubuğu sonradan çıkınca yatay çubuk belirmesin diye yeri baştan ayrılır.
        int w = _list.Width - SystemInformation.VerticalScrollBarWidth - others - 2;
        if (w > 120) _list.Columns[1].Width = w;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1;
        DwmSetWindowAttribute(Handle, 20 /*DWMWA_USE_IMMERSIVE_DARK_MODE*/, ref on, 4);
        // Klavyedeki medya tuşları (başka program almışsa sessizce geçilir).
        RegisterHotKey(Handle, 1, 0, 0xB3);     // oynat/duraklat
        RegisterHotKey(Handle, 2, 0, 0xB0);     // sonraki
        RegisterHotKey(Handle, 3, 0, 0xB1);     // önceki
        RegisterHotKey(Handle, 4, 0, 0xB2);     // durdur
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 /*WM_HOTKEY*/)
        {
            switch ((int)m.WParam)
            {
                case 1: PlayPause(); break;
                case 2: if (Player.Playing) Player.Send(new Command(CmdKind.Next)); break;
                case 3: if (Player.Playing) Player.Send(new Command(CmdKind.Prev)); break;
                case 4: if (Player.Playing) Player.Send(new Command(CmdKind.Stop)); break;
            }
        }
        base.WndProc(ref m);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        FitColumns();
        Player.OwnerHandle = Handle;
        Player.StartEngine();
        _timer.Start();
        new Thread(PipeLoop) { IsBackground = true, Name = "single-instance" }.Start();
        if (_startArgs.Length > 0) AddPaths(_startArgs, autoplay: true);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        FitColumns();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _timer.Stop();
        for (int i = 1; i <= 4; i++) UnregisterHotKey(Handle, i);
        Cursor = Cursors.WaitCursor;
        Player.Shutdown(4000);                  // sürücüyü kapatır, DAC'ı PCM'e alır
        base.OnFormClosing(e);
    }

    // ---- Komutlar ----

    void PlayPause()
    {
        if (Player.Playing) { Player.Send(new Command(CmdKind.TogglePause)); return; }
        if (Player.Tracks.Length == 0) { AddDialog(); return; }
        int i = _list.SelectedIndices.Count > 0 ? _list.SelectedIndices[0] : 0;
        Player.Send(new Command(CmdKind.Play, i));
    }

    void AddDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Select DSD files", Filter = "DSD (*.dsf;*.dff)|*.dsf;*.dff", Multiselect = true
        };
        if (dlg.ShowDialog(this) == DialogResult.OK) AddPaths(dlg.FileNames, autoplay: true);
    }

    void ClearList()
    {
        if (Player.Playing) Player.Send(new Command(CmdKind.Stop));
        Player.SetTracks(Array.Empty<DsdTrack>());
        _list.Items.Clear();
        _highlight = -1;
        _shown = -2;
    }

    void RemoveSelected()
    {
        if (_list.SelectedIndices.Count == 0) return;
        if (Player.Playing) { SetMessage("Cannot remove from the list while playing; stop first.", MsgLevel.Error); return; }
        var drop = new HashSet<int>(_list.SelectedIndices.Cast<int>());
        var keep = Player.Tracks.Where((_, i) => !drop.Contains(i)).ToArray();
        Player.SetTracks(keep);
        RebuildList();
    }

    public void AddPaths(IEnumerable<string> paths, bool autoplay)
    {
        var files = Program.Collect(paths.ToList());
        var added = new List<DsdTrack>();
        var errors = new List<string>();
        Cursor = Cursors.WaitCursor;
        foreach (var f in files)
        {
            try { added.Add(DsdTrack.Parse(f)); }
            catch (Exception ex) { errors.Add($"{Path.GetFileName(f)}: {ex.Message}"); }
        }
        Cursor = Cursors.Default;

        if (errors.Count > 0)
            SetMessage(errors.Count == 1 ? "Could not read — " + errors[0] : $"{errors.Count} files could not be read (first: {errors[0]})", MsgLevel.Error);
        if (added.Count == 0)
        {
            if (errors.Count == 0) SetMessage("No DSF/DFF files found.", MsgLevel.Error);
            return;
        }

        int start = Player.Tracks.Length;
        Player.SetTracks(Player.Tracks.Concat(added).ToArray());
        _list.BeginUpdate();
        for (int i = 0; i < added.Count; i++) _list.Items.Add(MakeItem(start + i, added[i]));
        _list.EndUpdate();
        FitColumns();
        if (errors.Count == 0) SetMessage($"{added.Count} tracks added.", MsgLevel.Info);
        if (autoplay && !Player.Playing) Player.Send(new Command(CmdKind.Play, start));
    }

    static ListViewItem MakeItem(int index, DsdTrack t)
    {
        var it = new ListViewItem((index + 1).ToString()) { UseItemStyleForSubItems = true };
        it.SubItems.Add(t.Title);
        it.SubItems.Add(t.Artist ?? "");
        it.SubItems.Add(t.Album ?? "");
        it.SubItems.Add(DsdTrack.RateName(t.SampleRate) + (t.Channels != 2 ? $" {t.Channels}ch" : ""));
        it.SubItems.Add(Fmt(t.Seconds));
        it.ToolTipText = t.Path;
        return it;
    }

    void RebuildList()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        var t = Player.Tracks;
        for (int i = 0; i < t.Length; i++) _list.Items.Add(MakeItem(i, t[i]));
        _list.EndUpdate();
        FitColumns();
        _highlight = -1;
        _shown = -2;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        bool handled = true;
        switch (e.KeyCode)
        {
            case Keys.Space: PlayPause(); break;
            case Keys.Right: if (Player.Playing) Player.Send(new Command(CmdKind.Seek, Seconds: 10)); break;
            case Keys.Left: if (Player.Playing) Player.Send(new Command(CmdKind.Seek, Seconds: -10)); break;
            case Keys.N when !e.Control: if (Player.Playing) Player.Send(new Command(CmdKind.Next)); break;
            case Keys.P when !e.Control: if (Player.Playing) Player.Send(new Command(CmdKind.Prev)); break;
            case Keys.Enter:
                if (_list.SelectedIndices.Count > 0) Player.Send(new Command(CmdKind.Play, _list.SelectedIndices[0]));
                break;
            case Keys.Delete: RemoveSelected(); break;
            case Keys.O when e.Control: AddDialog(); break;
            case Keys.A when e.Control: foreach (ListViewItem it in _list.Items) it.Selected = true; break;
            default: handled = false; break;
        }
        if (handled) { e.Handled = true; e.SuppressKeyPress = true; }
        base.OnKeyDown(e);
    }

    void OnDragEnterAny(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true) e.Effect = DragDropEffects.Copy;
    }

    void OnDragDropAny(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths) AddPaths(paths, autoplay: true);
    }

    // ---- Durum güncelleme ----

    void Tick()
    {
        while (!_inAlert && Player.Messages.TryDequeue(out var m))
        {
            if (m.level == MsgLevel.Alert)
            {
                _inAlert = true;
                SetMessage(m.text.Split('\n')[0], MsgLevel.Error);
                MessageBox.Show(this, m.text, "DSD Player", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _inAlert = false;
            }
            else SetMessage(m.text, m.level);
        }

        var tracks = Player.Tracks;
        int cur = Player.CurTrack;
        bool playing = Player.Playing && cur >= 0 && cur < tracks.Length;
        bool paused = Player.PausedState;

        if (cur != _shown || playing != _shownPlaying || paused != _shownPaused)
        {
            _shown = cur; _shownPlaying = playing; _shownPaused = paused;
            _play.Text = playing && !paused ? GPause : GPlay;
            _seek.Enabled = playing;
            Highlight(playing ? cur : -1);
            if (playing)
            {
                var t = tracks[cur];
                _title.Text = t.Title;
                string sub = string.Join(" — ", new[] { t.Artist, t.Album }.Where(s => !string.IsNullOrWhiteSpace(s)));
                _sub.Text = sub.Length > 0 ? sub : Path.GetFileName(Path.GetDirectoryName(t.Path)) ?? "";
                _format.Text = $"{Player.Format}  →  {Player.DriverName}";
                Text = $"{t.Title} — DSD Player";
            }
            else ShowIdle();
        }

        if (playing)
        {
            var t = tracks[cur];
            int bps = Math.Max(1, Player.Bps);
            double pos = Interlocked.Read(ref Player.PosBytes) / (double)bps;
            _pos.Text = Fmt(pos);
            _dur.Text = Fmt(t.Seconds);
            if (!_seek.Dragging) _seek.Value = t.Seconds > 0 ? pos / t.Seconds : 0;
            _format.Text = $"{Player.Format}  →  {Player.DriverName}" + (paused ? "  ·  paused" : "");
            long u = Player.Underruns;
            _info.Text = u > 0 ? $"dropouts: {u}" : "";
            _info.ForeColor = u > 0 ? ErrorColor : Dim;
        }
    }

    void ShowIdle()
    {
        _title.Text = "DSD Player";
        _sub.Text = Player.Tracks.Length == 0 ? "" : $"{Player.Tracks.Length} tracks · stopped";
        _format.Text = "native DSD · ASIO · bit-perfect";
        _pos.Text = "--:--";
        _dur.Text = "--:--";
        _seek.Value = 0;
        _info.Text = "";
        Text = "DSD Player";
    }

    void Highlight(int index)
    {
        if (_highlight == index) return;
        if (_highlight >= 0 && _highlight < _list.Items.Count)
        {
            var old = _list.Items[_highlight];
            old.Font = _list.Font;
            old.ForeColor = Fore;
        }
        _highlight = index;
        if (index >= 0 && index < _list.Items.Count)
        {
            var it = _list.Items[index];
            it.Font = _boldFont;
            it.ForeColor = Accent;
            it.EnsureVisible();
        }
    }

    void SetMessage(string text, MsgLevel level)
    {
        _msg.Text = text.Replace('\n', ' ');
        _msg.ForeColor = level == MsgLevel.Info ? Dim : ErrorColor;
    }

    static string Fmt(double sec)
    {
        if (!double.IsFinite(sec) || sec < 0) sec = 0;
        int t = (int)sec;
        return t >= 3600 ? $"{t / 3600}:{t / 60 % 60:00}:{t % 60:00}" : $"{t / 60:00}:{t % 60:00}";
    }

    // ---- Tek örnek: exe'ye sonradan sürüklenen dosyalar açık pencereye gelir ----

    void PipeLoop()
    {
        while (!IsDisposed)
        {
            try
            {
                using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1);
                server.WaitForConnection();
                using var rd = new StreamReader(server, Encoding.UTF8);
                var lines = new List<string>();
                string? l;
                while ((l = rd.ReadLine()) != null) if (l.Length > 0) lines.Add(l);
                BeginInvoke(() =>
                {
                    if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                    Activate();
                    if (lines.Count > 0) AddPaths(lines, autoplay: true);
                });
            }
            catch { Thread.Sleep(300); }
        }
    }

    sealed class DarkStripColors : ProfessionalColorTable
    {
        public override Color StatusStripGradientBegin => Panel2;
        public override Color StatusStripGradientEnd => Panel2;
        public override Color StatusStripBorder => Panel2;
    }
}
