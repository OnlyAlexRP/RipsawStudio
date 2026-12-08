using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using Microsoft.VisualBasic.FileIO;
using NAudio.Wave;
using RipsawStudio.Interop;
using RipsawStudio.Record;
using RipsawStudio.Render;
using Glyph = RipsawStudio.UI.Icon;   // Form has its own Icon property

namespace RipsawStudio.UI;

/// <summary>
/// Cuts a clip and balances its sound. The picture is never re-encoded, so the start lands on
/// a keyframe; the sound is mixed to one track with the volumes chosen here.
/// </summary>
internal sealed class ClipEditor : Form
{
    private const int EditBar = 208, ViewBar = 156;
    private const int FadeMs = 180;
    private int BarHeight => _editing ? EditBar : ViewBar;
    private const int Pad = 20;

    private readonly string _path;
    private readonly ClipInfo _info;
    private readonly AppSettings _settings;
    private readonly Action<string> _saved;

    private readonly ClipSurface _video = new();
    private readonly CloseButton _close = new();
    private readonly PauseMark _pauseMark = new();
    private readonly ClipTimeline _timeline = new();
    private readonly FlatButton _play = new() { Glyph = Glyph.Play, Width = 44 };
    private readonly FlatButton _markIn = new() { Width = 132 };
    private readonly FlatButton _markOut = new() { Width = 132 };
    private readonly FlatButton _export = new() { ButtonRole = FlatButton.Role.Accent, Width = 168 };
    private readonly Segmented _saveMode = new() { Width = 220 };
    private Task _thumbTask = Task.CompletedTask;
    private readonly FlatButton _edit = new() { Glyph = Glyph.Scissors, Width = 120 };
    private readonly FlatButton _folder = new() { Glyph = Glyph.Folder };
    private readonly Label _time = NewLabel(Theme.Mono, Theme.Text);
    private readonly Label _range = NewLabel(Theme.Small, Theme.TextDim);
    private readonly Label _status = NewLabel(Theme.Small, Theme.TextDim);
    // The shortcuts and what each render choice does, on hover or click instead of a paragraph under the bar.
    private readonly FlatButton _help = new() { Glyph = Glyph.Info, Text = "", Width = 30 };
    private readonly ToolTip _helpTip = new() { AutoPopDelay = 30000, InitialDelay = 150 };
    private readonly Slider[] _volumes;
    private readonly Label[] _volumeNames;
    private readonly Label[] _volumeValues;

    private ClipPlayer? _player;
    private long _in, _out, _position;
    private bool _exporting, _handedOff;

    // Reading the clip, then the editor; one window at a time.
    private bool _editing;
    private static bool _busy;
    // What an editor closing after a render keeps held for the player that replaces it.
    private static List<Form>? _handedOver;
    // Where the player that takes over after a render opens: on the editor's picture, not centred.
    private static Point? _nextLocation;
    private List<Form> _blocked = new();
    private readonly System.Windows.Forms.Timer _fade = new() { Interval = 15 };
    private readonly Stopwatch _fadeClock = new();
    private double _fadeFrom;
    private bool _fadingOut, _closed;

    private readonly CancellationTokenSource _closing = new();

    private static int _open;
    public static bool IsOpen => _open > 0;
    private bool _left;

    /// <summary>Once per window, as it starts to fade out: the sound, the backdrop and the menu come back alongside.</summary>
    private void LeaveClip()
    {
        if (_left) return;
        _left = true;
        if (--_open == 0) OpenChanged?.Invoke(false);
    }
    /// <summary>True while at least one editor is open: the main window silences the live sound meanwhile.</summary>
    public static event Action<bool>? OpenChanged;

    public ClipEditor(string path, ClipInfo info, AppSettings settings, Action<string> saved, bool editing = true)
    {
        SuspendLayout();
        _editing = editing;
        Opacity = 0;   // faded in once shown
        TopMost = settings.AlwaysOnTop;   // the backdrop is topmost then, and must stay underneath
        _path = path;
        _info = info;
        _settings = settings;
        _saved = saved;
        _in = 0;
        _out = info.DurationHns;

        Text = Tr("Edit {0}", Path.GetFileName(path));
        BackColor = Theme.Shell;
        ForeColor = Theme.Text;
        Font = Theme.Body;
        KeyPreview = true;
        // No frame and no title bar: the picture runs to the edges, a cross closes it.
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(920, 560);
        // The size it had last time, within the screen it opens on.
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        int bar = editing ? EditBar : ViewBar;
        ClientSize = new Size(Math.Min(settings.ClipWidth > 0 ? settings.ClipWidth : 1120, area.Width),
                              Math.Min((settings.ClipPictureHeight > 0 ? settings.ClipPictureHeight : 630) + bar, area.Height));
        if (_nextLocation is Point at) { StartPosition = FormStartPosition.Manual; Location = at; _nextLocation = null; }
        if (settings.ClipMaximized) WindowState = FormWindowState.Maximized;

        Controls.Add(_video);
        Controls.Add(_timeline);
        foreach (var c in new Control[] { _play, _markIn, _markOut, _export, _saveMode, _edit, _folder, _help, _time, _range, _status }) Controls.Add(c);

        // One volume per track. With the mic on its own track, the two can be balanced here.
        int tracks = Math.Max(0, Math.Min(2, info.AudioTracks));
        _volumes = new Slider[tracks];
        _volumeNames = new Label[tracks];
        _volumeValues = new Label[tracks];
        for (int i = 0; i < tracks; i++)
        {
            int track = i;
            _volumeNames[i] = NewLabel(Theme.Body, Theme.TextDim);
            _volumeNames[i].Text = tracks == 1 ? Tr("Sound") : track == 0 ? Tr("Game") : Tr("Microphone");
            _volumeValues[i] = NewLabel(Theme.Mono, Theme.TextDim);
            _volumes[i] = new Slider { Minimum = 0, Maximum = 200, Value = 100, SmallStep = 5, BackColor = Theme.Shell, Width = 220 };
            _volumes[i].ValueChanged += (_, _) => VolumeChanged(track);
            Controls.Add(_volumeNames[i]);
            Controls.Add(_volumes[i]);
            Controls.Add(_volumeValues[i]);
            VolumeChanged(track);
        }

        _markIn.Text = Tr("Start here (I)");
        _markOut.Text = Tr("End here (O)");
        _export.Text = Tr("Render");
        // A duplicate goes to a Renders folder beside the original; a replacement takes its place, the original to the Recycle Bin.
        _saveMode.Items = new[] { Tr("Duplicate"), Tr("Replace") };
        _saveMode.SetSelectedSilently(0);

        _edit.Text = Tr("Edit");
        _edit.Click += (_, _) => StartEditing();
        _folder.Text = Tr("Show in folder");
        _folder.Width = TextRenderer.MeasureText(_folder.Text, Theme.Body).Width + 52;
        _folder.Click += (_, _) => { try { Process.Start("explorer.exe", $"/select,\"{_path}\"")?.Dispose(); } catch { } };
        _fade.Tick += (_, _) => FadeStep();
        string help = Tr("Arrows or the wheel over the strip: move one frame, or one second with Shift.\nI and O: set the start and end at the play head. Space: play or pause.\nThe render encodes almost nothing again, so it is quick and keeps the original quality.\n\nDuplicate: the render goes to the Renders folder next to the original.\nReplace: the original goes to the Recycle Bin and the render takes its place.");
        _helpTip.SetToolTip(_help, help);
        // No duration: its timer would fire on a disposed button if the window closed first.
        _help.Click += (_, _) => _helpTip.Show(help, _help, 0, _help.Height + 4);
        _help.MouseLeave += (_, _) => _helpTip.Hide(_help);

        _timeline.Duration = info.DurationHns;
        if (!info.H264) _timeline.Keyframes = info.Keyframes;   // only where the start still snaps to them
        _timeline.Seek += (_, t) => SeekTo(t);
        // Dragging a handle pauses and shows the frame under it, so the cut can be placed by eye.
        _timeline.InMoved += (_, t) => { _player?.Pause(); SetIn(t); SeekTo(_in); };
        _timeline.OutMoved += (_, t) => { _player?.Pause(); SetOut(t); SeekTo(_out - Frame); };
        _timeline.Nudge += (_, n) => Step(n.Steps, n.Coarse);
        _timeline.SetThumbnailCount(40);
        _play.Click += (_, _) => _player?.Toggle();
        _markIn.Click += (_, _) => SetIn(_position);
        _markOut.Click += (_, _) => SetOut(_position);
        _export.Click += async (_, _) => await Export();
        // A click plays or pauses, a drag moves the window; a double click maximises and, like
        // YouTube, leaves playing as it was (its first click already toggled it).
        _video.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || e.Clicks != 1) return;
            var before = Location;
            DragWindow();
            if (Location == before) _player?.Toggle();
        };
        _video.MouseDoubleClick += (_, e) => { if (e.Button != MouseButtons.Left) return; _player?.Toggle(); ToggleMaximized(); };
        _close.Clicked += (_, _) => Close();

        UpdateRange();
        UpdateTime();
        ShowStatus("", false);
        ApplyMode();
        ResumeLayout(true);
    }

    /// <summary>
    /// Reads the clip off the UI thread, then opens it: a plain player, or the editor with
    /// <paramref name="editing"/>. Throws if the file cannot be played. Does nothing while one is open.
    /// </summary>
    public static async Task Open(string path, AppSettings settings, IWin32Window? owner, Action<string> saved, bool editing)
    {
        if (_busy) return;
        _busy = true;
        // Owned by the main window, not the menu: the menu closes while a clip is open.
        while (owner is Form { Owner: { } up }) owner = up;
        try
        {
            var info = await Task.Run(() => ClipInfo.Read(path));
            new ClipEditor(path, info, settings, saved, editing).Show(owner);
        }
        catch { _busy = false; throw; }
    }

    /// <summary>The player shows only the picture, the bar and play; the editor adds the marks, volumes and saving.</summary>
    private void ApplyMode()
    {
        foreach (Control c in new Control[] { _markIn, _markOut, _export, _saveMode, _help, _range }.Concat(_volumes).Concat(_volumeNames).Concat(_volumeValues))
            c.Visible = _editing;
        _edit.Visible = _folder.Visible = !_editing;
        _timeline.ShowMarks = _editing;
        PerformLayout();
    }

    private void StartEditing()
    {
        _editing = true;
        if (WindowState == FormWindowState.Normal)
        {
            var area = Screen.FromControl(this).WorkingArea;
            Height += EditBar - ViewBar;
            Top = Math.Max(area.Top, Math.Min(Top, area.Bottom - Height));
        }
        ApplyMode();
        _timeline.Focus();   // the hidden Edit button had it; a focused mark button would light up
    }

    // ---- opening and closing: a short fade, the rest of Ripsaw held while it is open ----

    private void FadeStep()
    {
        double p = Math.Min(1, _fadeClock.ElapsedMilliseconds / (double)FadeMs);
        double eased = 1 - (1 - p) * (1 - p);
        Opacity = _fadingOut ? _fadeFrom * (1 - eased) : eased;
        if (p < 1) return;
        _fade.Stop();
        if (_fadingOut) { _closed = true; Close(); }
        else StartPlayer();
    }

    /// <summary>Lets the main window and the menu be clicked again. Before the editor hides, so Windows gives them the focus back.</summary>
    private void ReleaseOthers()
    {
        foreach (var f in _blocked) if (!f.IsDisposed) f.Enabled = true;
        _blocked.Clear();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel) return;
        _closing.Cancel();   // stops the thumbnails and any render still running
        RememberSize();
        _helpTip.Hide(_help);
        ReleaseOthers();
        // Only a close asked for here fades; Ripsaw quitting or Windows shutting down must not be held up.
        if (_closed || e.CloseReason != CloseReason.UserClosing || !Visible || WindowState == FormWindowState.Minimized) return;
        e.Cancel = true;
        if (_fadingOut) return;
        _fadingOut = true;
        // The picture comes from a swap chain, which cannot fade with the window: a still of it
        // covers the window first, then the player goes and only GDI is left to fade.
        var still = new Bitmap(Math.Max(1, Width), Math.Max(1, Height));
        using (var g = Graphics.FromImage(still)) { var hdc = g.GetHdc(); PrintWindow(Handle, hdc, 2); g.ReleaseHdc(hdc); }
        var cover = new PictureBox { Image = still, Bounds = ClientRectangle };
        Controls.Add(cover);
        cover.BringToFront();
        cover.Update();
        _close.Hide();
        _pauseMark.Hide();
        _player?.Dispose();
        _player = null;
        LeaveClip();
        _fadeFrom = Opacity;
        _fadeClock.Restart();
        _fade.Start();
    }

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, int flags);

    private static Label NewLabel(Font font, Color colour, ContentAlignment align = ContentAlignment.MiddleLeft) =>
        new() { Font = font, ForeColor = colour, BackColor = Theme.Shell, AutoSize = false, TextAlign = align };

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    private const int WM_NCHITTEST = 0x84, WM_NCLBUTTONDOWN = 0xA1, HTCAPTION = 2;
    /// <summary>How far in from the edge the cursor resizes the window.</summary>
    internal const int Grip = 6;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x20000;   // CS_DROPSHADOW: without a frame the window would sit flat on the desktop
            return cp;
        }
    }

    /// <summary>The picture moves the window, the way a title bar would.</summary>
    private void DragWindow()
    {
        if (WindowState == FormWindowState.Maximized) return;
        ReleaseCapture();
        SendMessage(Handle, WM_NCLBUTTONDOWN, HTCAPTION, IntPtr.Zero);
    }

    private void ToggleMaximized() =>
        WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;

    /// <summary>The edges and corners resize, as a frame would.</summary>
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg != WM_NCHITTEST || WindowState == FormWindowState.Maximized) return;
        var p = PointToClient(new Point((short)(m.LParam.ToInt64() & 0xFFFF), (short)((m.LParam.ToInt64() >> 16) & 0xFFFF)));
        bool left = p.X < Grip, right = p.X >= ClientSize.Width - Grip, top = p.Y < Grip, bottom = p.Y >= ClientSize.Height - Grip;
        int hit = top && left ? 13 : top && right ? 14 : bottom && left ? 16 : bottom && right ? 17
            : left ? 10 : right ? 11 : top ? 12 : bottom ? 15 : 0;
        if (hit != 0) m.Result = hit;
    }

    protected override void OnMove(EventArgs e) { base.OnMove(e); PlaceClose(); }

    private void PlaceClose()
    {
        if (!_video.IsHandleCreated) return;
        if (_pauseMark.IsHandleCreated)
            _pauseMark.Location = _video.PointToScreen(new Point((_video.Width - _pauseMark.Width) / 2, (_video.Height - _pauseMark.Height) / 2));
        if (_close.IsHandleCreated) _close.Location = _video.PointToScreen(new Point(_video.Width - _close.Width - 14, 14));
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_open++ == 0) OpenChanged?.Invoke(true);
        // Back above the backdrop the main window just showed, keeping the focus where it is.
        SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);   // NOSIZE | NOMOVE | NOACTIVATE
        // Everything else in Ripsaw waits while the clip is open, so a stray click cannot start another one.
        _blocked = Application.OpenForms.Cast<Form>().Where(f => f != this && f is not Overlay && f.Enabled).ToList();
        foreach (var f in _blocked) f.Enabled = false;
        if (_handedOver is not null) { _blocked.AddRange(_handedOver); _handedOver = null; }
        _fadeClock.Restart();
        _fade.Start();

        var cancel = _closing.Token;
        _thumbTask = Task.Run(() =>
        {
            try { ClipThumbnails.Generate(_path, _info, 40, 72, (i, bmp) => { if (cancel.IsCancellationRequested) bmp.Dispose(); else UiOrDispose(() => _timeline.SetThumbnail(i, bmp), bmp); }, cancel); }
            catch { /* a bar without pictures still works */ }
        });
    }

    private void UiOrDispose(Action action, IDisposable leftover)
    {
        if (IsDisposed || !IsHandleCreated) { leftover.Dispose(); return; }
        try { BeginInvoke(action); } catch (InvalidOperationException) { leftover.Dispose(); }
    }

    /// <summary>After the fade in: the swap chain cannot draw into a window that is still see-through.</summary>
    private void StartPlayer()
    {
        _close.Owner = this;
        _pauseMark.Owner = this;
        _close.ShowOver();
        _pauseMark.Fade(true);   // it opens paused
        PlaceClose();
        _player = new ClipPlayer(_path, _info, _video.Handle, _video.Width, _video.Height, _settings.Adapter, _settings.AudioOutputId);
        _player.PositionChanged += (t, seek) => Ui(() =>
        {
            // A seek takes a moment to decode: what the player shows until then is from before the click.
            if (_player is null || !_player.IsLatest(seek)) return;
            _position = t; _timeline.Position = t; UpdateTime();
        });
        _player.PlayingChanged += playing => Ui(() =>
        {
            _play.Glyph = playing ? Glyph.Pause : Glyph.Play;
            if (_fadingOut) return;
            _pauseMark.Fade(!playing);
            PlaceClose();
        });
        _player.Failed += message => Ui(() => ShowStatus(message, true));
        for (int i = 0; i < _volumes.Length; i++) _player.SetGain(i, _volumes[i].Value / 100f);
        _player.SetRange(_in, _out);
    }

    private void Ui(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(action); } catch (InvalidOperationException) { }
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_volumes is null) return;   // a layout pass can come from the base constructor, before the fields exist
        int w = ClientSize.Width, h = ClientSize.Height;
        int top = h - BarHeight;
        _video.SetBounds(0, 0, w, Math.Max(1, top));
        _timeline.SetBounds(Pad - 14, top + 8, w - 2 * Pad + 28, ClipTimeline.PreferredHeight);

        int row = top + 8 + ClipTimeline.PreferredHeight + 10;
        _play.SetBounds(Pad, row, 44, 32);
        _time.SetBounds(Pad + 54, row, 170, 32);
        _markIn.SetBounds(Pad + 230, row, _markIn.Width, 32);
        _markOut.SetBounds(_markIn.Right + 8, row, _markOut.Width, 32);
        _range.SetBounds(_markOut.Right + 14, row, Math.Max(10, w - _markOut.Right - 14 - Pad - _export.Width - 12), 32);
        _export.SetBounds(w - Pad - _export.Width, row, _export.Width, 32);
        _edit.SetBounds(w - Pad - _edit.Width, row, _edit.Width, 32);
        _folder.SetBounds(_edit.Left - 8 - _folder.Width, row, _folder.Width, 32);
        if (!_editing)
        {
            _status.SetBounds(_time.Right + 10, row, Math.Max(10, _folder.Left - _time.Right - 20), 32);
            _player?.Resize(_video.Width, _video.Height);
            PlaceClose();
            return;
        }

        int x = Pad, line = row + 46;
        for (int i = 0; i < _volumes.Length; i++)
        {
            _volumeNames[i].SetBounds(x, line, 84, 24);
            _volumes[i].SetBounds(x + 88, line + 1, 160, 22);
            _volumeValues[i].SetBounds(x + 256, line, 56, 24);
            x += 330;
        }
        _saveMode.SetBounds(w - Pad - _saveMode.Width, line - 3, _saveMode.Width, 30);
        _help.SetBounds(_saveMode.Left - 8 - _help.Width, line - 3, _help.Width, 30);
        _status.SetBounds(Pad, line + 30, w - 2 * Pad, 22);
        _player?.Resize(_video.Width, _video.Height);
        PlaceClose();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            case Keys.Space: _player?.Toggle(); break;
            case Keys.I when _editing: SetIn(_position); break;
            case Keys.O when _editing: SetOut(_position); break;
            case Keys.Left: Step(-1, e.Shift); break;
            case Keys.Right: Step(1, e.Shift); break;
            case Keys.Home: SeekTo(_in); break;
            case Keys.End: SeekTo(_out); break;
            case Keys.Escape:
                if (WindowState == FormWindowState.Maximized) ToggleMaximized(); else Close();
                break;
            default: base.OnKeyDown(e); return;
        }
        // Space would otherwise also click whichever button has the focus.
        e.Handled = e.SuppressKeyPress = true;
    }

    private long Frame => _info.Fps > 0 ? (long)Math.Round(10_000_000 / _info.Fps) : 166_667;

    /// <summary>In the editor a step is a frame (a second with Shift) and pauses; in the player it is five seconds.</summary>
    private void Step(int steps, bool coarse)
    {
        if (!_editing) { SeekTo(_position + steps * 50_000_000L); return; }
        _player?.Pause();
        SeekTo(_position + steps * (coarse ? 10_000_000L : Frame));
    }

    private void SeekTo(long t)
    {
        // Only the kept part plays: a click outside it lands on the nearest mark.
        _position = Math.Clamp(t, _in, _out);
        _timeline.Position = _position;
        UpdateTime();
        _player?.Seek(_position);
    }

    private void SetIn(long t)
    {
        // H.264 starts at any frame (the render encodes the few up to the next keyframe again);
        // other codecs only on a keyframe, so the mark shows where it really starts.
        t = Math.Clamp(t, 0, _info.DurationHns);
        _in = _info.H264 ? t : _info.KeyframeAtOrBefore(t);
        if (_out <= _in) _out = _info.DurationHns;
        UpdateRange();
    }

    private void SetOut(long t)
    {
        t = Math.Clamp(t, 0, _info.DurationHns);
        if (t <= _in) return;
        _out = t;
        UpdateRange();
    }

    private void UpdateRange()
    {
        _timeline.In = _in;
        _timeline.Out = _out;
        _player?.SetRange(_in, _out);
        if (!_exporting) ShowStatus("", false);
        _range.Text = Tr("Clip: {0} to {1} ({2})", Clock(_in), Clock(_out), Clock(_out - _in));
    }

    private void UpdateTime() => _time.Text = $"{Clock(_position)} / {Clock(_info.DurationHns)}";

    internal static string Clock(long hns)
    {
        var t = TimeSpan.FromTicks(Math.Max(0, hns));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss\.ff") : t.ToString(@"m\:ss\.ff");
    }

    private void VolumeChanged(int track)
    {
        _volumeValues[track].Text = $"{_volumes[track].Value} %";
        _player?.SetGain(track, _volumes[track].Value / 100f);
    }

    private void ShowStatus(string text, bool error)
    {
        _status.ForeColor = error ? Theme.Warning : Theme.TextDim;
        _status.Text = text;
    }

    private async Task Export()
    {
        if (_exporting) return;
        _exporting = true;
        _export.Enabled = _saveMode.Enabled = false;
        bool replace = _saveMode.SelectedIndex == 1;
        // A replacement is rendered beside the original first: the original stays whole until the render is.
        string output = replace
            ? Path.Combine(Path.GetDirectoryName(_path)!, Path.GetFileNameWithoutExtension(_path) + ".rendering" + Path.GetExtension(_path))
            : ClipExporter.OutputPathFor(_path);
        var gains = _volumes.Select(v => v.Value / 100f).ToArray();
        var progress = new Progress<double>(p => ShowStatus(Tr("Rendering... {0} %", (int)(p * 100)), false));
        // Closing the window drops the render: nothing is saved and the original stays as it was.
        var cancel = _closing.Token;
        bool rendered = false;
        try
        {
            long start = _in, end = _out;
            await Task.Run(() => ClipExporter.Export(_path, start, end, gains, _settings.AudioBitrateKbps, output, progress, cancel, _info.Keyframes));
            cancel.ThrowIfCancellationRequested();   // closed as the last frames went out
            rendered = true;
            if (replace) { await ReplaceOriginal(output); return; }
            _saved(output);
            await ShowRendered(output);
        }
        catch (Exception ex)
        {
            // Once the original is in the Recycle Bin the render is all that is left here: keep it.
            if (!rendered || (replace && File.Exists(_path))) try { File.Delete(output); } catch { }
            if (!_fadingOut && !IsDisposed) ShowStatus(Tr("Could not render: {0}", ex.Message), true);
        }
        finally
        {
            _exporting = false;
            if (!IsDisposed) _export.Enabled = _saveMode.Enabled = true;
        }
    }

    private async Task ReplaceOriginal(string rendered)
    {
        // The player and the thumbnails have the original open, and Windows will not move a file in use.
        _player?.Dispose();
        _player = null;
        _closing.Cancel();
        try { await _thumbTask; } catch { }
        var created = File.GetCreationTime(_path);
        var written = File.GetLastWriteTime(_path);
        await Task.Run(() => FileSystem.DeleteFile(_path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin));
        File.Move(rendered, _path);
        // Same dates, so it keeps its place in Captures.
        File.SetCreationTime(_path, created);
        File.SetLastWriteTime(_path, written);
        _saved(_path);
        await ShowRendered(_path);
    }

    /// <summary>After a render the editor makes way for the player, on the rendered clip.</summary>
    private async Task ShowRendered(string path)
    {
        if (_fadingOut || IsDisposed) return;   // closed meanwhile: the clip is saved, nothing more to show
        // Opened before this one closes, so the backdrop, the silence and the held windows carry over.
        _busy = false;
        RememberSize();
        if (WindowState == FormWindowState.Normal) _nextLocation = Location;
        _handedOver = _blocked;
        _blocked = new();
        try { await Open(path, _settings, Owner, _saved, false); }
        catch
        {
            // The render is saved all the same: say so, and only stay if there is still a clip to show.
            ReleaseHandedOver();
            ShowStatus(Tr("Saved {0}", Path.GetFileName(path)), false);
            if (_player is null) Close();
            return;
        }
        _handedOff = true;
        // Queued behind the player's Shown, so the clip count never drops to zero in between.
        BeginInvoke(new Action(Close));
    }

    private void RememberSize()
    {
        _settings.ClipMaximized = WindowState == FormWindowState.Maximized;
        if (WindowState != FormWindowState.Normal) return;
        _settings.ClipWidth = ClientSize.Width;
        _settings.ClipPictureHeight = ClientSize.Height - BarHeight;
    }

    private static void ReleaseHandedOver()
    {
        _nextLocation = null;
        foreach (var f in _handedOver ?? new()) if (!f.IsDisposed) f.Enabled = true;
        _handedOver = null;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _player?.Dispose();
        _player = null;
        _close.Dispose();
        _pauseMark.Dispose();
        _fade.Dispose();
        _helpTip.Dispose();
        _closing.Cancel();
        _closing.Dispose();
        foreach (var cover in Controls.OfType<PictureBox>()) cover.Image?.Dispose();   // the fade-out still
        if (!_handedOff) _busy = false;   // else it belongs to the player that took over
        LeaveClip();
        base.OnFormClosed(e);
    }
}

/// <summary>
/// The window the player draws into. Near the window's edge it lets the cursor through to the
/// form, so the frameless window can still be resized from there.
/// </summary>
internal sealed class ClipSurface : Control
{
    private const int WS_CLIPSIBLINGS = 0x04000000;

    public ClipSurface()
    {
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
        BackColor = Color.Black;
        TabStop = false;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style |= WS_CLIPSIBLINGS;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x84 /* WM_NCHITTEST */ && FindForm() is { WindowState: not FormWindowState.Maximized } form)
        {
            var p = form.PointToClient(new Point((short)(m.LParam.ToInt64() & 0xFFFF), (short)((m.LParam.ToInt64() >> 16) & 0xFFFF)));
            int g = ClipEditor.Grip;
            if (p.X < g || p.Y < g || p.X >= form.ClientSize.Width - g || p.Y >= form.ClientSize.Height - g)
            {
                m.Result = -1;   // HTTRANSPARENT: the form underneath answers with its resize edge
                return;
            }
        }
        base.WndProc(ref m);
    }
}

/// <summary>The pause sign in the middle of a paused picture. Clicks go through to the picture, which plays.</summary>
internal sealed class PauseMark : Overlay
{
    private const int FadeMs = 160;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };
    private readonly Stopwatch _clock = new();
    private byte _from;
    private bool _in;

    public PauseMark()
    {
        Size = new Size(84, 84);
        _timer.Tick += (_, _) => Step();
    }

    /// <summary>Fades in (paused) or out (playing).</summary>
    public void Fade(bool show)
    {
        if (show == _in && (show ? Visible : !Visible || _timer.Enabled)) return;
        _in = show;
        if (show && !Visible) { Alpha = 0; Flash(0); }
        _from = Alpha;
        _clock.Restart();
        _timer.Start();
    }

    private void Step()
    {
        double p = Math.Min(1, _clock.ElapsedMilliseconds / (double)FadeMs);
        Alpha = (byte)Math.Round(_in ? _from + (255 - _from) * p : _from * (1 - p));
        if (p < 1) return;
        _timer.Stop();
        if (!_in) Hide();
    }

    protected override void Draw(Graphics g)
    {
        using (var disc = new SolidBrush(Color.FromArgb(150, 0, 0, 0))) g.FillEllipse(disc, 0, 0, Width - 1, Height - 1);
        Icons.Draw(g, Glyph.Pause, new RectangleF(26, 26, Width - 52, Height - 52), Color.White, 2f);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>A round cross floating over the picture's corner: faint at rest, solid under the cursor.</summary>
internal sealed class CloseButton : Overlay
{
    private bool _hot;

    public event EventHandler? Clicked;

    public CloseButton()
    {
        Size = new Size(34, 34);
        Cursor = Cursors.Hand;
    }

    protected override bool ClickThrough => false;

    public void ShowOver()
    {
        _ = Handle;
        Render();
        Show();
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hot = true; Render(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hot = false; Render(); }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location)) Clicked?.Invoke(this, EventArgs.Empty);
    }

    protected override void Draw(Graphics g)
    {
        // The faint state still has some alpha everywhere in the disc, so the whole disc takes clicks.
        using (var disc = new SolidBrush(Color.FromArgb(_hot ? 235 : 90, 0, 0, 0))) g.FillEllipse(disc, 0, 0, Width - 1, Height - 1);
        Icons.Draw(g, Glyph.Cross, new RectangleF(11, 11, Width - 22, Height - 22), Color.FromArgb(_hot ? 255 : 150, 255, 255, 255), 1.8f);
    }
}

/// <summary>
/// The clip as a strip of pictures under a time ruler. In the editor the parts left out are
/// shaded and a handle at each end of the kept part can be dragged; the time under the cursor,
/// or of the handle being dragged, shows above the strip.
/// </summary>
internal sealed class ClipTimeline : Control
{
    public const int PreferredHeight = 88;
    private const int Side = 14;          // room for the handles outside the strip
    private const int HandleWidth = 12;
    private const int RulerHeight = 22;
    private enum Drag { None, Head, In, Out }
    private Drag _drag;
    private long _in, _out, _position;
    private int _hoverX = -1;
    private Bitmap?[] _thumbs = Array.Empty<Bitmap?>();

    public long Duration { get; set; } = 1;
    public long[] Keyframes { get; set; } = Array.Empty<long>();
    public long In { get => _in; set { _in = value; Invalidate(); } }
    public long Out { get => _out; set { _out = value; Invalidate(); } }
    public long Position { get => _position; set { _position = value; Invalidate(); } }
    /// <summary>Off in the plain player: only the strip and the play head.</summary>
    public bool ShowMarks { get; set; } = true;

    public event EventHandler<long>? Seek;
    public event EventHandler<long>? InMoved;
    public event EventHandler<long>? OutMoved;
    /// <summary>The wheel over the strip: +1 or -1 per notch, Shift held for bigger steps.</summary>
    public event EventHandler<(int Steps, bool Coarse)>? Nudge;

    public ClipTimeline()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Shell;
        Cursor = Cursors.Hand;
    }

    public void SetThumbnailCount(int count) => _thumbs = new Bitmap?[count];

    public void SetThumbnail(int index, Bitmap bmp)
    {
        if (IsDisposed || index < 0 || index >= _thumbs.Length) { bmp.Dispose(); return; }
        _thumbs[index]?.Dispose();
        _thumbs[index] = bmp;
        Invalidate();
    }

    private RectangleF Strip => new(Side, RulerHeight + 6, Math.Max(1, Width - 2 * Side), Height - RulerHeight - 10);
    private float X(long t) => Side + (Width - 2f * Side) * Math.Clamp(t, 0, Duration) / Math.Max(1, Duration);
    private long T(int x) => Math.Clamp((long)((double)(x - Side) / Math.Max(1, Width - 2 * Side) * Duration), 0, Duration);
    private RectangleF InHandle => new(X(_in) - HandleWidth, Strip.Top, HandleWidth, Strip.Height);
    private RectangleF OutHandle => new(X(_out), Strip.Top, HandleWidth, Strip.Height);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var strip = Strip;
        DrawRuler(g, strip);

        using (var shape = FlatButton.Rounded(Rectangle.Round(strip), 6))
        {
            var state = g.Save();
            g.SetClip(shape);
            using (var empty = new SolidBrush(Theme.Field)) g.FillRectangle(empty, strip);
            DrawThumbnails(g, strip);
            if (ShowMarks)
                using (var shade = new SolidBrush(Color.FromArgb(185, 12, 13, 15)))
                {
                    g.FillRectangle(shade, RectangleF.FromLTRB(strip.Left, strip.Top, X(_in), strip.Bottom));
                    g.FillRectangle(shade, RectangleF.FromLTRB(X(_out), strip.Top, strip.Right, strip.Bottom));
                }
            // While the start is dragged it jumps between keyframes; their ticks show where it can land.
            if (_drag == Drag.In)
                using (var tick = new Pen(Color.FromArgb(220, 255, 255, 255), 1.5f))
                    foreach (long k in Keyframes) g.DrawLine(tick, X(k), strip.Bottom - 10, X(k), strip.Bottom);
            g.Restore(state);
        }

        if (ShowMarks)
        {
            using var accent = new SolidBrush(Theme.Accent);
            g.FillRectangle(accent, X(_in), strip.Top, X(_out) - X(_in), 3);
            g.FillRectangle(accent, X(_in), strip.Bottom - 3, X(_out) - X(_in), 3);
            DrawHandle(g, InHandle, true);
            DrawHandle(g, OutHandle, false);
        }

        float head = X(_position);
        using (var line = new Pen(Color.White, 2)) g.DrawLine(line, head, strip.Top - 4, head, strip.Bottom + 3);
        using (var knob = new SolidBrush(Color.White)) g.FillEllipse(knob, head - 5, strip.Top - 9, 10, 10);

        // The time under the cursor, or of what is being dragged.
        long? shown = _drag switch
        {
            Drag.In => _in,
            Drag.Out => _out,
            Drag.Head => _position,
            _ => _hoverX >= 0 ? T(_hoverX) : null,
        };
        if (shown is { } t) DrawBubble(g, X(t), ClipEditor.Clock(t));
    }

    private void DrawRuler(Graphics g, RectangleF strip)
    {
        double seconds = Duration / 1e7;
        double pxPerSecond = strip.Width / Math.Max(0.001, seconds);
        double[] steps = { 0.1, 0.25, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600 };
        double step = steps.FirstOrDefault(x => x * pxPerSecond >= 78, 3600);
        double minorStep = step / 5;
        using var minor = new Pen(Theme.Line);
        using var major = new Pen(Theme.TextFaint);
        using var text = new SolidBrush(Theme.TextDim);
        for (int i = 0; i * minorStep <= seconds + 1e-6; i++)
        {
            float x = strip.Left + (float)(i * minorStep * pxPerSecond);
            bool isMajor = i % 5 == 0;
            g.DrawLine(isMajor ? major : minor, x, RulerHeight - (isMajor ? 7 : 4), x, RulerHeight);
            if (!isMajor) continue;
            string label = RulerLabel(i * minorStep, step);
            var size = g.MeasureString(label, Theme.Small);
            if (x + size.Width / 2 > Width) continue;
            g.DrawString(label, Theme.Small, text, Math.Max(0, x - size.Width / 2), 0);
        }
    }

    private static string RulerLabel(double seconds, double step)
    {
        var t = TimeSpan.FromSeconds(Math.Floor(seconds + 1e-6));
        string whole = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
        return step < 1 ? whole + "." + ((int)Math.Round(seconds * 100) % 100).ToString("00") : whole;
    }

    private void DrawThumbnails(Graphics g, RectangleF strip)
    {
        if (_thumbs.Length == 0) return;
        int cells = Math.Max(1, (int)Math.Ceiling(strip.Width / (strip.Height * 16f / 9f)));
        float cellWidth = strip.Width / cells;
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        for (int c = 0; c < cells; c++)
        {
            int index = Math.Clamp((int)((c + 0.5) / cells * _thumbs.Length), 0, _thumbs.Length - 1);
            if (_thumbs[index] is not { } bmp) continue;
            CaptureTile.DrawCover(g, bmp, Rectangle.Round(new RectangleF(strip.Left + c * cellWidth, strip.Top, cellWidth + 1, strip.Height)));
        }
    }

    private void DrawHandle(Graphics g, RectangleF r, bool left)
    {
        var which = left ? Drag.In : Drag.Out;
        bool hot = _drag == which || (_drag == Drag.None && _hoverX >= 0 && Grabbed(_hoverX) == which);
        using var shape = FlatButton.Rounded(Rectangle.Round(r), 4);
        using (var fill = new SolidBrush(hot ? ControlPaint.Light(Theme.Accent, 0.3f) : Theme.Accent)) g.FillPath(fill, shape);
        using var grip = new Pen(Color.FromArgb(230, 255, 255, 255), 1.5f);
        float cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
        g.DrawLine(grip, cx - 2, cy - 8, cx - 2, cy + 8);
        g.DrawLine(grip, cx + 2, cy - 8, cx + 2, cy + 8);
    }

    private void DrawBubble(Graphics g, float x, string label)
    {
        var size = g.MeasureString(label, Theme.Small);
        var r = new RectangleF(Math.Clamp(x - size.Width / 2 - 6, 0, Math.Max(0, Width - size.Width - 12)), 0, size.Width + 12, RulerHeight);
        using (var shape = FlatButton.Rounded(Rectangle.Round(r), 5))
        using (var fill = new SolidBrush(Color.FromArgb(245, 46, 48, 54)))
            g.FillPath(fill, shape);
        using var text = new SolidBrush(Color.White);
        g.DrawString(label, Theme.Small, text, r.Left + 6, r.Top + (r.Height - size.Height) / 2);
    }

    private Drag Grabbed(int x)
    {
        if (!ShowMarks) return Drag.Head;
        bool onIn = RectangleF.Inflate(InHandle, 5, 0).Contains(x, Strip.Top + 1);
        bool onOut = RectangleF.Inflate(OutHandle, 5, 0).Contains(x, Strip.Top + 1);
        // When the two touch, the one on the cursor's side of their meeting point wins.
        if (onIn && onOut) return x < (X(_in) + X(_out)) / 2 ? Drag.In : Drag.Out;
        return onIn ? Drag.In : onOut ? Drag.Out : Drag.Head;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        if (e.Button != MouseButtons.Left) return;
        _drag = Grabbed(e.X);
        Capture = true;
        MoveTo(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        _hoverX = e.X;
        if (_drag == Drag.None)
        {
            Cursor = Grabbed(e.X) is Drag.In or Drag.Out ? Cursors.SizeWE : Cursors.Hand;
            Invalidate();
            return;
        }
        MoveTo(e.X);
    }

    private void MoveTo(int x)
    {
        long t = T(x);
        switch (_drag)
        {
            case Drag.In: InMoved?.Invoke(this, t); break;
            case Drag.Out: OutMoved?.Invoke(this, t); break;
            case Drag.Head: Seek?.Invoke(this, t); break;
        }
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        _drag = Drag.None;
        Capture = false;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverX = -1;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        Nudge?.Invoke(this, (e.Delta > 0 ? 1 : -1, ModifierKeys.HasFlag(Keys.Shift)));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) foreach (var bmp in _thumbs) bmp?.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// Plays a clip into a window on its own thread: the picture through the same renderer as the
/// live preview, the sound mixed by <see cref="ClipAudio"/> with the editor's volumes.
/// </summary>
internal sealed class ClipPlayer : IDisposable
{
    private readonly BlockingCollection<Action?> _commands = new();
    private readonly Thread _thread;
    private readonly string _path;
    private readonly ClipInfo _info;
    private readonly IntPtr _hwnd;
    private readonly string? _adapter, _outputId;
    private int _width, _height;

    // Everything below belongs to the player thread.
    private Presenter? _presenter;
    private IMFSourceReader? _video;
    private ClipAudio? _audio;
    private WasapiOut? _output;
    private BufferedWaveProvider? _buffer;
    private IMFSample? _next;
    private long _nextTime;
    private long _position;
    private long? _seekTo;
    private long _seeksAsked;   // any thread
    private long _seeksDone;
    private bool _playing;
    // Playback keeps to the part being kept: it starts at the start mark and stops at the end one.
    private long _rangeIn, _rangeOut = long.MaxValue;
    private bool _atRangeEnd;
    private readonly Stopwatch _clock = new();
    private long _base;
    private long _latencyHns;
    private float[] _mix = Array.Empty<float>();
    private byte[] _bytes = Array.Empty<byte>();
    private readonly float[] _gains = { 1f, 1f };

    /// <summary>The position, and which seek it follows: see <see cref="IsLatest"/>.</summary>
    public event Action<long, long>? PositionChanged;
    public event Action<bool>? PlayingChanged;
    public event Action<string>? Failed;

    public ClipPlayer(string path, ClipInfo info, IntPtr hwnd, int width, int height, string? adapter, string? outputId)
    {
        _path = path;
        _info = info;
        _hwnd = hwnd;
        _width = width;
        _height = height;
        _adapter = adapter;
        _outputId = outputId;
        _thread = new Thread(Run) { IsBackground = true, Name = "clip player" };
        _thread.Start();
    }

    // A seek asked just before must land first, or play would start from the old position.
    public void Toggle() => _commands.Add(() => { if (_playing) PauseNow(); else { ApplySeek(); Play(); } });
    public void Pause() => _commands.Add(() => { if (_playing) PauseNow(); });
    /// <summary>Seeks are coalesced: dragging the play head only decodes the last position asked for.</summary>
    public void Seek(long t)
    {
        long n = Interlocked.Increment(ref _seeksAsked);
        _commands.Add(() => { _seekTo = t; _atRangeEnd = false; _seeksDone = n; });
    }

    /// <summary>False for a position reported before the last seek asked for was applied.</summary>
    public bool IsLatest(long seek) => seek == Interlocked.Read(ref _seeksAsked);
    public void SetRange(long start, long end) => _commands.Add(() => { _rangeIn = start; _rangeOut = end; });
    public void Resize(int width, int height) => _commands.Add(() =>
    {
        _width = width;
        _height = height;
        _presenter?.Resize(width, height);
        if (!_playing) _seekTo ??= _position;   // redraw the still frame at the new size
    });
    public void SetGain(int track, float gain) => _commands.Add(() =>
    {
        if (track < _gains.Length) _gains[track] = gain;
        if (_audio is not null && track < _audio.Gains.Length) _audio.Gains[track] = gain;
    });

    private void Run()
    {
        try
        {
            Open();
            SeekTo(0);
            while (true)
            {
                if (_commands.TryTake(out var command, _playing ? 2 : Timeout.Infinite))
                {
                    if (command is null) return;
                    command();
                    while (_commands.TryTake(out command))
                    {
                        if (command is null) return;
                        command();
                    }
                }
                ApplySeek();
                if (_playing) Step();
            }
        }
        catch (Exception ex) { Failed?.Invoke(ex.Message); }
        finally { Close(); }
    }

    private void ApplySeek()
    {
        if (_seekTo is not long t) return;
        _seekTo = null;
        SeekTo(t);
    }

    private void Open()
    {
        _presenter = new Presenter(_adapter) { VSync = true };
        _presenter.AttachWindow(_hwnd, _width, _height);

        MfHelpers.Check(Mf.MFCreateAttributes(out var attrs, 3), "MFCreateAttributes(player)");
        try
        {
            MfHelpers.SetUnknown(attrs, Mf.MF_SOURCE_READER_D3D_MANAGER, _presenter.DeviceManager);
            MfHelpers.SetU32(attrs, Mf.MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, 1);
            MfHelpers.SetU32(attrs, Mf.MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);
            MfHelpers.Check(Mf.MFCreateSourceReaderFromURL(_path, attrs, out _video), "MFCreateSourceReaderFromURL(player)");
        }
        finally { MfHelpers.Release(attrs); }
        _video.SetStreamSelection(Mf.ALL_STREAMS, false);
        _video.SetStreamSelection(Mf.FIRST_VIDEO_STREAM, true);
        MfHelpers.Check(Mf.MFCreateMediaType(out var type), "MFCreateMediaType(player)");
        try
        {
            MfHelpers.SetGuid(type, Mf.MF_MT_MAJOR_TYPE, Mf.MFMediaType_Video);
            MfHelpers.SetGuid(type, Mf.MF_MT_SUBTYPE, Mf.MFVideoFormat_NV12);
            MfHelpers.Check(_video.SetCurrentMediaType(Mf.FIRST_VIDEO_STREAM, IntPtr.Zero, type), "SetCurrentMediaType(player)");
        }
        finally { MfHelpers.Release(type); }

        // Silent playback beats no editor when the sound cannot be decoded or played.
        try
        {
            _audio = ClipAudio.Open(_path);
            if (_audio is null) return;
            for (int i = 0; i < _audio.Gains.Length && i < _gains.Length; i++) _audio.Gains[i] = _gains[i];
            _buffer = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(_audio.SampleRate, _audio.Channels))
            {
                BufferDuration = TimeSpan.FromSeconds(1),
                DiscardOnBufferOverflow = true,
                ReadFully = true,
            };
            const int latencyMs = 60;
            using var enumerator = new MMDeviceEnumerator();
            MMDevice device;
            try { device = _outputId is null ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia) : enumerator.GetDevice(_outputId); }
            catch { device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia); }
            _output = new WasapiOut(device, AudioClientShareMode.Shared, true, latencyMs);
            _output.Init(_buffer);
            _latencyHns = latencyMs * 10_000L;
        }
        catch (Exception ex)
        {
            _output?.Dispose();
            _output = null;
            _audio?.Dispose();
            _audio = null;
            Failed?.Invoke(Tr("No sound in the preview: {0}", ex.Message));
        }
    }

    private IMFSample? ReadFrame(out long time)
    {
        while (true)
        {
            int hr = _video!.ReadSample(Mf.FIRST_VIDEO_STREAM, 0, out _, out uint flags, out time, out var sample);
            if (MfHelpers.Failed(hr)) throw new MfException(hr, "ReadSample(player)");
            if (sample is not null) return sample;
            if (((Mf.SourceReaderFlags)flags).HasFlag(Mf.SourceReaderFlags.EndOfStream)) return null;
        }
    }

    /// <summary>Shows the frame on screen at <paramref name="t"/>: decoding starts at the keyframe before it.</summary>
    private void SeekTo(long t)
    {
        t = Math.Clamp(t, 0, _info.DurationHns);
        ReleaseNext();
        ClipInfo.Seek(_video!, t);
        long half = _info.Fps > 0 ? (long)(5_000_000 / _info.Fps) : 0;
        IMFSample? frame;
        long time;
        while ((frame = ReadFrame(out time)) is not null && time < t - half) MfHelpers.Release(frame);
        if (frame is not null)
        {
            _presenter!.Present(frame, _info.Width, _info.Height);
            MfHelpers.Release(frame);
            _position = time;
        }
        else _position = t;
        PositionChanged?.Invoke(_position, _seeksDone);
        if (_playing) Restart();
    }

    private void Play()
    {
        long frame = _info.Fps > 0 ? (long)(10_000_000 / _info.Fps) : 0;
        if (_atRangeEnd || _position < _rangeIn - frame / 2 || _position >= Math.Min(_rangeOut, _info.DurationHns) - frame)
            SeekTo(_rangeIn);
        _atRangeEnd = false;
        _playing = true;
        Restart();
        _output?.Play();
        PlayingChanged?.Invoke(true);
    }

    private void PauseNow()
    {
        _playing = false;
        _output?.Pause();
        _buffer?.ClearBuffer();
        PlayingChanged?.Invoke(false);
    }

    /// <summary>Starts the clock at the frame on screen, with the sound read again from the same point.</summary>
    private void Restart()
    {
        _base = _position;
        _clock.Restart();
        if (_audio is null) return;
        _buffer!.ClearBuffer();
        _audio.Seek(_position);
        FeedAudio();
    }

    private void FeedAudio()
    {
        if (_audio is null || _buffer is null) return;
        int frames = _audio.SampleRate / 50;
        int samples = frames * _audio.Channels;
        if (_mix.Length < samples) { _mix = new float[samples]; _bytes = new byte[samples * 4]; }
        while (_buffer.BufferedDuration.TotalMilliseconds < 200)
        {
            int got = _audio.Read(_mix, frames);
            if (got == 0) return;
            Buffer.BlockCopy(_mix, 0, _bytes, 0, got * _audio.Channels * 4);
            _buffer.AddSamples(_bytes, 0, got * _audio.Channels * 4);
        }
    }

    private void Step()
    {
        FeedAudio();
        // The picture waits for the sound to come out of the speakers.
        long now = _base + _clock.Elapsed.Ticks - _latencyHns;
        if (_next is null)
        {
            _next = ReadFrame(out _nextTime);
            if (_next is null)
            {
                PauseNow();
                _position = _info.DurationHns;
                PositionChanged?.Invoke(_position, _seeksDone);
                return;
            }
        }
        if (_nextTime >= _rangeOut)
        {
            PauseNow();
            _atRangeEnd = true;
            return;
        }
        if (_nextTime > now) return;
        _presenter!.Present(_next, _info.Width, _info.Height);
        _position = _nextTime;
        ReleaseNext();
        PositionChanged?.Invoke(_position, _seeksDone);
    }

    private void ReleaseNext()
    {
        MfHelpers.Release(_next);
        _next = null;
    }

    private void Close()
    {
        ReleaseNext();
        _output?.Dispose();
        _audio?.Dispose();
        MfHelpers.Release(_video);
        _presenter?.Dispose();
    }

    public void Dispose()
    {
        _commands.Add(null);
        if (_thread.Join(3000)) _commands.Dispose();
    }
}
