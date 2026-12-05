using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Text.Json;

namespace LockWidgets;

// `LockWidgets.exe --preview <dir>`: self-check, collect live data, and write what the widgets would show:
// <widget>.template.json + <widget>.data.json (paste both into https://adaptivecards.microsoft.com/designer),
// the package icon, and light/dark picker screenshots (a static mock of each card's layout with live data).
static class Preview
{
    public static async Task Run(string dir)
    {
        SelfCheck();
        Directory.CreateDirectory(dir);
        var snap = await Collector.Collect(Store.Load());
        Store.Save(snap);
        var now = DateTimeOffset.UtcNow;
        foreach (var id in new[] { "GitHub_Heatmap", "Agent_Quotas" })
        {
            var (template, data) = Cards.For(id, snap, now);
            File.WriteAllText(Path.Combine(dir, $"{id}.template.json"), template);
            File.WriteAllText(Path.Combine(dir, $"{id}.data.json"), data);
        }
        foreach (var (kind, file) in new[] { (Render.IconKind.Provider, "icon.png"), (Render.IconKind.Heatmap, "icon_heatmap.png"), (Render.IconKind.Quotas, "icon_quotas.png") })
            using (var b = Render.Icon(kind)) b.Save(Path.Combine(dir, file));
        foreach (var dark in new[] { true, false })
        {
            var theme = dark ? "dark" : "light";
            using (var b = HeatmapShot(snap.GitHub, dark)) b.Save(Path.Combine(dir, $"shot_heatmap_{theme}.png"));
            using (var b = QuotasShot(snap.Quotas, now, dark)) b.Save(Path.Combine(dir, $"shot_quotas_{theme}.png"));
        }
        File.WriteAllText(Path.Combine(dir, "snapshot.json"), JsonSerializer.Serialize(new
        {
            github = snap.GitHub is { } g ? new { g.Total, g.Streak, g.Stale, days = g.Days.Length } : null,
            snap.Quotas,
            log = Path.Combine(Store.Dir, "log.jsonl"),
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    // Picker screenshots at 2x the small card's content area (268x92 -> 536x184), same layout as the cards.
    const int W = 536, H = 184;

    static Bitmap HeatmapShot(Heatmap? h, bool dark)
    {
        var (bmp, g, fg, sub) = Shot(dark);
        using (g)
        {
            if (h is null) { Text(g, "Connect GitHub", 26, false, sub, 0, 70); return bmp; }
            using var grid = Image.FromStream(new MemoryStream(Render.HeatmapPng(h, dark)));
            float gw = W - 176, gh = gw * grid.Height / grid.Width;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(grid, 0, (H - gh) / 2, gw, gh);
            float x = W - 158;
            Text(g, h.Total.ToString("N0"), 40, true, fg, x, 8);
            Text(g, "contributions", 24, false, sub, x, 56);
            Text(g, h.Streak.ToString(), 40, true, fg, x, 96);
            Text(g, "day streak", 24, false, sub, x, 144);
        }
        return bmp;
    }

    static Bitmap QuotasShot(Quota[] quotas, DateTimeOffset now, bool dark)
    {
        var (bmp, g, fg, sub) = Shot(dark);
        using (g)
        {
            Text(g, Cards.Reset(quotas, now), 22, false, sub, 0, H - 30);
            float rowH = H / 3f, cellW = (W - 152) / 3f;
            for (int i = 0; i < quotas.Length && i < 3; i++)
            {
                var q = quotas[i];
                float y = i * rowH;
                Text(g, q.Name, 24, true, q.Stale ? sub : fg, 0, y + 8);
                for (int j = 0; j < q.Windows.Length && j < 3; j++)
                {
                    var w = q.Windows[j];
                    float x = 152 + j * cellW;
                    var label = Text(g, w.Label + " ", 24, false, sub, x, y);
                    Text(g, $"{w.Remaining:0}", 24, true, q.Stale ? sub : fg, x + label.Width - 2, y);
                    using var bar = Image.FromStream(new MemoryStream(Render.BarPng(w.Remaining, q.Stale, dark)));
                    g.DrawImage(bar, x, y + 36, cellW - 16, (cellW - 16) * bar.Height / bar.Width);
                }
            }
        }
        return bmp;
    }

    static (Bitmap, Graphics, Color fg, Color sub) Shot(bool dark)
    {
        var bmp = new Bitmap(W, H);
        var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias; // ClearType smears on transparent backgrounds
        var fg = dark ? Color.White : Color.FromArgb(26, 26, 26);
        return (bmp, g, fg, Color.FromArgb(160, fg));
    }

    static SizeF Text(Graphics g, string s, float px, bool bold, Color c, float x, float y)
    {
        using var f = new Font("Segoe UI Variable Text", px, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        using var b = new SolidBrush(c);
        g.DrawString(s, f, b, x, y);
        return g.MeasureString(s, f);
    }

    static void SelfCheck()
    {
        Check(Cards.Short(TimeSpan.FromMinutes(135)) == "2h" && Cards.Short(TimeSpan.FromHours(50)) == "2d"
              && Cards.Short(TimeSpan.FromSeconds(20)) == "1m" && Cards.Short(TimeSpan.FromMinutes(-5)) == "now", "short countdown");
        Check(Cards.Severity(41) == "good" && Cards.Severity(40) == "warning" && Cards.Severity(15) == "warning"
              && Cards.Severity(14.9) == "attention", "severity thresholds");
        Check(Collector.Span(18000) == "5h" && Collector.Span(604800) == "Wk" && Collector.Span(2592000) == "30d", "window labels");
        var q = new Quota("x", [new Window("5h", 80, null), new Window("Wk", 12, null)]);
        Check(q.Tightest?.Label == "Wk" && new Quota("y", []).Tightest is null, "tightest window");
        var d = DateOnly.FromDateTime(DateTime.Today);
        Day D(int ago, int n) => new(d.AddDays(-ago), n, n > 0 ? 1 : 0);
        Check(Collector.Streak([D(3, 1), D(2, 2), D(1, 1), D(0, 0)]) == 3, "streak tolerates empty today");
        Check(Collector.Streak([D(2, 1), D(1, 0), D(0, 4)]) == 1, "streak breaks on gap");
        var png = Render.HeatmapPng(new Heatmap(1, 1, [.. Enumerable.Range(0, 119).Select(i => D(118 - i, i % 5))]), dark: true);
        var t = DateTimeOffset.UtcNow;
        Check(Cards.Reset([new("A", [new("5h", 30, t.AddHours(2))]), new("B", [new("Wk", 10, t.AddDays(3)), new("5h", 90, null)])], t) == "B Wk ↻3d"
              && Cards.Reset([new("A", [new("5h", 41, t)])], t) == "", "footer reset picks the tightest window under 40%");
        Check(png.Length < 3000, $"heatmap PNG stays small for the widget host ({png.Length} bytes)");
    }

    static void Check(bool ok, string what)
    {
        if (!ok) throw new UnreachableException("self-check failed: " + what);
    }
}
