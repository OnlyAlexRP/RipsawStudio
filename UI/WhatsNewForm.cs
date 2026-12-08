using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace RipsawStudio.UI;

/// <summary>
/// What a new version brings, shown once on the first launch after an update. Its look is fixed
/// by WhatsNew/DESIGN.md: a new version only adds its cards and its pictures, never a new layout.
/// </summary>
internal sealed class WhatsNewForm : Form
{
    private sealed record Card(string Title, string Body);

    /// <summary>
    /// The cards of each version that has some. Card n shows WhatsNew/&lt;version&gt;/&lt;language&gt;/n.png,
    /// or WhatsNew/&lt;version&gt;/n.png when the picture is the same in every language.
    /// </summary>
    private static readonly Dictionary<string, Card[]> Notes = new()
    {
        ["1.8"] = new Card[]
        {
            new("Edit your clips", "In Captures, open a clip and click Edit: cut it to the exact frame, adjust the sound and render it in seconds."),
            new("Your microphone on its own track", "It's in Recording > Audio: when you edit a clip, your voice and the game each get their own volume."),
            new("Chinese and Japanese", "Ripsaw Studio now speaks Simplified Chinese, Traditional Chinese and Japanese. The language is chosen in Settings > General."),
        },
    };

    // DESIGN.md, "Layout": every size below is in pixels at 100 % and is part of the design.
    private const int Pad = 32, ImageWidth = 720, ImageHeight = 405, HeaderHeight = 22, ImageTop = Pad + HeaderHeight + 14;
    private const int TitleTop = ImageTop + ImageHeight + 24, TitleHeight = 30, BodyTop = TitleTop + TitleHeight + 6, BodyHeight = 46;
    private const int FooterTop = BodyTop + BodyHeight + 22;

    private static readonly Font TitleFont = new(Theme.Body.FontFamily, 15f, FontStyle.Bold);

    private readonly string _version;
    private readonly Card[] _cards;
    private readonly Image?[] _images;
    private readonly FlatButton _skip = new() { ButtonRole = FlatButton.Role.Ghost };
    private readonly FlatButton _back = new();
    private readonly FlatButton _next = new() { ButtonRole = FlatButton.Role.Accent };
    private int _index;

    /// <summary>First launch of this version by hand (Windows opening it at start-up waits for the next).</summary>
    public static bool IsNew(AppSettings settings) =>
        settings.LastSeenVersion != CurrentVersion && !StartWithWindows.LaunchedByIt();

    /// <summary>Shows the cards of this version if they have not been seen yet. Run on the UI thread once the main window is up.</summary>
    public static void ShowIfNew(IWin32Window owner, AppSettings settings, Action save)
    {
        string version = CurrentVersion;
        if (!IsNew(settings)) return;
        settings.LastSeenVersion = version;
        save();
        if (!Notes.ContainsKey(version)) return;
        using var form = new WhatsNewForm(version);
        if (form._images[0] is null) return;   // pictures missing from the install: nothing worth showing
        form.ShowDialog(owner);
    }

    public static string CurrentVersion => $"{UpdateChecker.Current.Major}.{UpdateChecker.Current.Minor}";

    internal WhatsNewForm(string version)
    {
        var cards = Notes[version];
        _version = version;
        _cards = cards;
        _images = Enumerable.Range(1, cards.Length).Select(n => LoadImage(version, n)).ToArray();

        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.Shell;
        ForeColor = Theme.Text;
        Font = Theme.Body;
        KeyPreview = true;
        ClientSize = new Size(Pad * 2 + ImageWidth, FooterTop + 32 + Pad);

        _skip.Text = Tr("Skip");
        _skip.Click += (_, _) => Close();
        _back.Text = Tr("Back");
        _back.Click += (_, _) => Go(_index - 1);
        _next.Click += (_, _) => Go(_index + 1);
        Controls.Add(_skip);
        Controls.Add(_back);
        Controls.Add(_next);
        Go(0);
    }

    private static Image? LoadImage(string version, int n)
    {
        string root = Path.Combine(AppContext.BaseDirectory, "WhatsNew", version);
        foreach (var path in new[] { Path.Combine(root, Loc.Current, $"{n}.png"), Path.Combine(root, $"{n}.png"), Path.Combine(root, "en", $"{n}.png") })
        {
            if (!File.Exists(path)) continue;
            try
            {
                // Copied out of the stream so the file is not held open.
                using var stream = File.OpenRead(path);
                using var image = Image.FromStream(stream);
                return new Bitmap(image);
            }
            catch { }
        }
        return null;
    }

    private void Go(int index)
    {
        if (index >= _cards.Length) { Close(); return; }
        _index = Math.Max(0, index);
        bool last = _index == _cards.Length - 1;
        _next.Text = last ? Tr("Let's go") : Tr("Next");
        bool back = _index > 0;
        _skip.Visible = !last;
        _back.Visible = back;
        int Fit(FlatButton b) => Math.Max(96, TextRenderer.MeasureText(b.Text, b.Font).Width + 40);
        // Right to left: Next, then Back, then Skip, each only where it applies.
        int right = ClientSize.Width - Pad;
        // Visible reads false until the window is shown, so what applies is said here.
        foreach (var (b, shown) in new[] { (_next, true), (_back, back), (_skip, !last) })
        {
            if (!shown) continue;
            b.Width = Fit(b);
            b.Location = new Point(right - b.Width, FooterTop);
            right = b.Left - 8;
        }
        Invalidate();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Escape: Close(); return true;
            case Keys.Right: case Keys.Enter: case Keys.Space: Go(_index + 1); return true;
            case Keys.Left: Go(_index - 1); return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _next.Focus();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Rounded corners and the system shadow on Windows 11; ignored on Windows 10.
        int round = DWMWCP_ROUND;
        DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        using (var edge = new Pen(Theme.CardBorder)) g.DrawRectangle(edge, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);

        TextRenderer.DrawText(g, Tr("What's new in Ripsaw Studio {0}", _version), Theme.BodyBold,
            new Rectangle(Pad, Pad, ImageWidth, HeaderHeight), Theme.Accent, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

        var frame = new Rectangle(Pad, ImageTop, ImageWidth, ImageHeight);
        using (var path = FlatButton.Rounded(frame, 8))
        {
            using (var fill = new SolidBrush(Theme.Rail)) g.FillPath(fill, path);
            if (_images[_index] is Image image)
            {
                var clip = g.Clip;
                g.SetClip(path);
                g.DrawImage(image, frame);
                g.Clip = clip;
            }
            using var edge = new Pen(Theme.CardBorder);
            g.DrawPath(edge, path);
        }

        var card = _cards[_index];
        TextRenderer.DrawText(g, Tr(card.Title), TitleFont, new Rectangle(Pad, TitleTop, ImageWidth, TitleHeight), Theme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        TextRenderer.DrawText(g, Tr(card.Body), Theme.Large, new Rectangle(Pad, BodyTop, ImageWidth, BodyHeight), Theme.TextDim,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);

        // Progress: the current card is a wider accent pill, the others small grey dots.
        int x = Pad, y = FooterTop + 16 - 4;
        for (int i = 0; i < _cards.Length; i++)
        {
            int w = i == _index ? 22 : 8;
            using var dot = FlatButton.Rounded(new Rectangle(x, y, w, 8), 4);
            using var brush = new SolidBrush(i == _index ? Theme.Accent : Theme.Track);
            g.FillPath(brush, dot);
            x += w + 8;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) foreach (var image in _images) image?.Dispose();
        base.Dispose(disposing);
    }

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
