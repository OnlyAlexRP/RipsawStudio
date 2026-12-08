using System.Drawing.Drawing2D;

namespace RipsawStudio.UI;

internal enum Icon
{
    None, Record, Info, Refresh, Download, Stopwatch, Folder,
    Camera, Stop, Play, Pause, Scissors, Chip, Rewind, Trash, Star, StarFilled, Check, Pencil, Cross,
}

/// <summary>
/// Icons drawn with primitives rather than taken from an icon font. Segoe's symbol fonts
/// differ between Windows builds, and a wrong codepoint shows up as a blank box. Geometry
/// renders the same everywhere.
/// </summary>
internal static class Icons
{
    public static void Draw(Graphics g, Icon icon, RectangleF r, Color colour, float weight = 1.6f)
    {
        if (icon == Icon.None) return;
        var mode = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(colour, weight) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var brush = new SolidBrush(colour);

        switch (icon)
        {
            case Icon.Record:
                g.DrawEllipse(pen, r.X, r.Y, r.Width, r.Height);
                g.FillEllipse(brush, r.X + r.Width * 0.28f, r.Y + r.Height * 0.28f, r.Width * 0.44f, r.Height * 0.44f);
                break;

            case Icon.Info:
                g.DrawEllipse(pen, r.X, r.Y, r.Width, r.Height);
                g.FillEllipse(brush, r.X + r.Width * 0.44f, r.Y + r.Height * 0.22f, r.Width * 0.13f, r.Height * 0.13f);
                g.DrawLine(pen, r.X + r.Width * 0.5f, r.Y + r.Height * 0.45f, r.X + r.Width * 0.5f, r.Y + r.Height * 0.75f);
                break;

            case Icon.Refresh:
                g.DrawArc(pen, r.X, r.Y, r.Width, r.Height, 40, 280);
                g.DrawLines(pen, new[]
                {
                    new PointF(r.Right - r.Width * 0.12f, r.Y),
                    new PointF(r.Right, r.Y + r.Height * 0.28f),
                    new PointF(r.Right - r.Width * 0.32f, r.Y + r.Height * 0.3f),
                });
                break;

            case Icon.Download:
                g.DrawLine(pen, r.X + r.Width * 0.5f, r.Y, r.X + r.Width * 0.5f, r.Y + r.Height * 0.62f);
                g.DrawLines(pen, new[]
                {
                    new PointF(r.X + r.Width * 0.24f, r.Y + r.Height * 0.38f),
                    new PointF(r.X + r.Width * 0.5f, r.Y + r.Height * 0.64f),
                    new PointF(r.X + r.Width * 0.76f, r.Y + r.Height * 0.38f),
                });
                g.DrawLine(pen, r.X, r.Bottom, r.Right, r.Bottom);
                break;

            case Icon.Stopwatch:
                g.DrawEllipse(pen, r.X, r.Y + r.Height * 0.16f, r.Width, r.Height * 0.84f);
                g.DrawLine(pen, r.X + r.Width * 0.34f, r.Y, r.X + r.Width * 0.66f, r.Y);
                g.DrawLine(pen, r.X + r.Width * 0.5f, r.Y + r.Height * 0.36f,
                                r.X + r.Width * 0.5f, r.Y + r.Height * 0.58f);
                g.DrawLine(pen, r.X + r.Width * 0.5f, r.Y + r.Height * 0.58f,
                                r.X + r.Width * 0.7f, r.Y + r.Height * 0.58f);
                break;

            case Icon.Folder:
                g.DrawLines(pen, new[]
                {
                    new PointF(r.X, r.Bottom),
                    new PointF(r.X, r.Y + r.Height * 0.16f),
                    new PointF(r.X + r.Width * 0.4f, r.Y + r.Height * 0.16f),
                    new PointF(r.X + r.Width * 0.52f, r.Y + r.Height * 0.36f),
                    new PointF(r.Right, r.Y + r.Height * 0.36f),
                    new PointF(r.Right, r.Bottom),
                    new PointF(r.X, r.Bottom),
                });
                break;

            case Icon.Camera:
                g.DrawRectangle(pen, r.X, r.Y + r.Height * 0.22f, r.Width, r.Height * 0.66f);
                g.DrawLine(pen, r.X + r.Width * 0.3f, r.Y + r.Height * 0.22f,
                                r.X + r.Width * 0.42f, r.Y + r.Height * 0.06f);
                g.DrawLine(pen, r.X + r.Width * 0.42f, r.Y + r.Height * 0.06f,
                                r.X + r.Width * 0.62f, r.Y + r.Height * 0.06f);
                g.DrawEllipse(pen, r.X + r.Width * 0.32f, r.Y + r.Height * 0.38f, r.Width * 0.36f, r.Height * 0.36f);
                break;

            case Icon.Stop:
                using (var path = FlatButton.Rounded(Rectangle.Round(r), 2))
                    g.FillPath(brush, path);
                break;

            case Icon.Pause:
                g.FillRectangle(brush, r.X + r.Width * 0.12f, r.Y, r.Width * 0.28f, r.Height);
                g.FillRectangle(brush, r.X + r.Width * 0.6f, r.Y, r.Width * 0.28f, r.Height);
                break;

            case Icon.Play:
                g.FillPolygon(brush, new[]
                {
                    new PointF(r.X + r.Width * 0.16f, r.Y),
                    new PointF(r.Right, r.Y + r.Height * 0.5f),
                    new PointF(r.X + r.Width * 0.16f, r.Bottom),
                });
                break;

            case Icon.Chip:
                g.DrawRectangle(pen, r.X + r.Width * 0.18f, r.Y + r.Height * 0.18f, r.Width * 0.64f, r.Height * 0.64f);
                for (int i = 0; i < 3; i++)
                {
                    float t = r.X + r.Width * (0.3f + i * 0.2f);
                    g.DrawLine(pen, t, r.Y, t, r.Y + r.Height * 0.18f);
                    g.DrawLine(pen, t, r.Y + r.Height * 0.82f, t, r.Bottom);
                    float s = r.Y + r.Height * (0.3f + i * 0.2f);
                    g.DrawLine(pen, r.X, s, r.X + r.Width * 0.18f, s);
                    g.DrawLine(pen, r.X + r.Width * 0.82f, s, r.Right, s);
                }
                break;

            case Icon.Rewind:
                // Two arrowheads pointing back, over a bar: rewind, not just "play backwards".
                g.FillPolygon(brush, new[]
                {
                    new PointF(r.X + r.Width * 0.54f, r.Y + r.Height * 0.14f),
                    new PointF(r.X + r.Width * 0.54f, r.Bottom - r.Height * 0.14f),
                    new PointF(r.X + r.Width * 0.16f, r.Y + r.Height * 0.5f),
                });
                g.FillPolygon(brush, new[]
                {
                    new PointF(r.Right, r.Y + r.Height * 0.14f),
                    new PointF(r.Right, r.Bottom - r.Height * 0.14f),
                    new PointF(r.X + r.Width * 0.62f, r.Y + r.Height * 0.5f),
                });
                g.DrawLine(pen, r.X + r.Width * 0.08f, r.Y + r.Height * 0.16f,
                                r.X + r.Width * 0.08f, r.Bottom - r.Height * 0.16f);
                break;

            case Icon.Trash:
                g.DrawLine(pen, r.X + r.Width * 0.14f, r.Y + r.Height * 0.24f,
                                r.Right - r.Width * 0.14f, r.Y + r.Height * 0.24f);
                g.DrawLines(pen, new[]
                {
                    new PointF(r.X + r.Width * 0.38f, r.Y + r.Height * 0.24f),
                    new PointF(r.X + r.Width * 0.42f, r.Y),
                    new PointF(r.Right - r.Width * 0.42f, r.Y),
                    new PointF(r.Right - r.Width * 0.38f, r.Y + r.Height * 0.24f),
                });
                g.DrawLines(pen, new[]
                {
                    new PointF(r.X + r.Width * 0.22f, r.Y + r.Height * 0.24f),
                    new PointF(r.X + r.Width * 0.28f, r.Bottom),
                    new PointF(r.Right - r.Width * 0.28f, r.Bottom),
                    new PointF(r.Right - r.Width * 0.22f, r.Y + r.Height * 0.24f),
                });
                g.DrawLine(pen, r.X + r.Width * 0.38f, r.Y + r.Height * 0.4f,
                                r.X + r.Width * 0.4f, r.Bottom - r.Height * 0.14f);
                g.DrawLine(pen, r.X + r.Width * 0.5f, r.Y + r.Height * 0.4f,
                                r.X + r.Width * 0.5f, r.Bottom - r.Height * 0.14f);
                g.DrawLine(pen, r.Right - r.Width * 0.38f, r.Y + r.Height * 0.4f,
                                r.Right - r.Width * 0.4f, r.Bottom - r.Height * 0.14f);
                break;

            case Icon.Star:
            case Icon.StarFilled:
            {
                var points = new PointF[10];
                float cx = r.X + r.Width / 2, cy = r.Y + r.Height * 0.54f;
                for (int i = 0; i < 10; i++)
                {
                    double a = -Math.PI / 2 + i * Math.PI / 5;
                    float radius = (i % 2 == 0 ? 0.52f : 0.22f) * r.Width;
                    points[i] = new PointF(cx + (float)Math.Cos(a) * radius, cy + (float)Math.Sin(a) * radius);
                }
                if (icon == Icon.StarFilled) g.FillPolygon(brush, points);
                g.DrawPolygon(pen, points);
                break;
            }

            case Icon.Check:
                g.DrawLines(pen, new[]
                {
                    new PointF(r.X + r.Width * 0.1f, r.Y + r.Height * 0.52f),
                    new PointF(r.X + r.Width * 0.4f, r.Y + r.Height * 0.8f),
                    new PointF(r.Right - r.Width * 0.08f, r.Y + r.Height * 0.2f),
                });
                break;

            case Icon.Scissors:
                g.DrawEllipse(pen, r.X, r.Bottom - r.Height * 0.36f, r.Width * 0.34f, r.Height * 0.34f);
                g.DrawEllipse(pen, r.Right - r.Width * 0.34f, r.Bottom - r.Height * 0.36f, r.Width * 0.34f, r.Height * 0.34f);
                g.DrawLine(pen, r.X + r.Width * 0.27f, r.Bottom - r.Height * 0.33f, r.Right - r.Width * 0.12f, r.Y);
                g.DrawLine(pen, r.Right - r.Width * 0.27f, r.Bottom - r.Height * 0.33f, r.X + r.Width * 0.12f, r.Y);
                break;

            case Icon.Pencil:
                g.DrawPolygon(pen, new[]
                {
                    new PointF(r.X + r.Width * 0.08f, r.Bottom - r.Height * 0.08f),
                    new PointF(r.X + r.Width * 0.14f, r.Bottom - r.Height * 0.34f),
                    new PointF(r.Right - r.Width * 0.3f, r.Y + r.Height * 0.08f),
                    new PointF(r.Right - r.Width * 0.08f, r.Y + r.Height * 0.3f),
                    new PointF(r.X + r.Width * 0.34f, r.Bottom - r.Height * 0.14f),
                });
                break;

            case Icon.Cross:
                g.DrawLine(pen, r.X + r.Width * 0.15f, r.Y + r.Height * 0.15f, r.Right - r.Width * 0.15f, r.Bottom - r.Height * 0.15f);
                g.DrawLine(pen, r.Right - r.Width * 0.15f, r.Y + r.Height * 0.15f, r.X + r.Width * 0.15f, r.Bottom - r.Height * 0.15f);
                break;
        }

        g.SmoothingMode = mode;
    }
}
