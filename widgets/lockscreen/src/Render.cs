using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO.Compression;

namespace LockWidgets;

// Images the host can't draw: the contribution grid and the hairline quota bars. They are written as tiny
// indexed PNGs because the widget host silently drops larger data-URI images (~8 KB failed, ~0.5 KB renders).
// Everything is drawn at 2x for HiDPI and has a light and a dark variant (picked via $host.hostTheme).
static class Render
{
    // Sequential green, validated with the dataviz ordinal checks on #2b2b2b (dark) and #f9f9f9 (light).
    static readonly Color[] HeatDark = [Rgba(255, 255, 255, 26), Hex("#246b3a"), Hex("#2a8a47"), Hex("#33ad58"), Hex("#4ade6a")];
    static readonly Color[] HeatLight = [Rgba(0, 0, 0, 20), Hex("#57b96b"), Hex("#3a9a51"), Hex("#277a3c"), Hex("#175a2b")];
    // Status steps from the dataviz reference palette (CVD-separable by lightness); always shown next to the number.
    static readonly Dictionary<string, Color> Status = new()
    {
        ["good"] = Hex("#0aac23"), ["warning"] = Hex("#fbb315"), ["attention"] = Hex("#dc3c3d"),
    };

    const int Pitch = 24, Cell = 19, Radius = 4; // 2x pixels: 12px logical pitch

    public static byte[] HeatmapPng(Heatmap h, bool dark)
    {
        var levels = dark ? HeatDark : HeatLight;
        var ring = dark ? Color.White : Rgba(0, 0, 0, 230);
        var sunday = h.Days[0].Date.AddDays(-(int)h.Days[0].Date.DayOfWeek);
        int weeks = (h.Days[^1].Date.DayNumber - sunday.DayNumber) / 7 + 1;
        var canvas = new Canvas(weeks * Pitch - (Pitch - Cell), 7 * Pitch - (Pitch - Cell));
        foreach (var d in h.Days)
        {
            int x = (d.Date.DayNumber - sunday.DayNumber) / 7 * Pitch, y = (int)d.Date.DayOfWeek * Pitch;
            canvas.RoundRect(x, y, Cell, Cell, Radius, levels[d.Level]);
        }
        var today = h.Days[^1];
        int tx = (today.Date.DayNumber - sunday.DayNumber) / 7 * Pitch, ty = (int)today.Date.DayOfWeek * Pitch;
        canvas.Ring(tx, ty, Cell, Cell, Radius, 2, ring); // "you are here"
        return canvas.Png();
    }

    // 132x6 at 2x -> a 3px hairline in a ~66px column.
    public static byte[] BarPng(double remaining, bool stale, bool dark)
    {
        const int w = 132, h = 6;
        var canvas = new Canvas(w, h);
        canvas.RoundRect(0, 0, w, h, h / 2, dark ? Rgba(255, 255, 255, 38) : Rgba(0, 0, 0, 28));
        if (remaining > 0)
        {
            var c = Status[Cards.Severity(remaining)];
            canvas.RoundRect(0, 0, Math.Max(h, (int)Math.Round(w * Math.Min(remaining, 100) / 100)), h, h / 2, stale ? Rgba(c.R, c.G, c.B, 110) : c);
        }
        return canvas.Png();
    }

    public static string DataUri(byte[] png) => "data:image/png;base64," + Convert.ToBase64String(png);

    public enum IconKind { Provider, Heatmap, Quotas }

    // 192px icons, drawn with few large shapes so they survive the 16-24px title-bar size on light and dark.
    public static Bitmap Icon(IconKind kind)
    {
        var bmp = new Bitmap(192, 192);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        void Box(Color c, float x, float y, float w, float h, float r)
        {
            using var b = new SolidBrush(c);
            g.FillRoundedRectangle(b, new RectangleF(x, y, w, h), new SizeF(r, r));
        }
        var track = Rgba(128, 128, 128, 80);
        switch (kind)
        {
            case IconKind.Heatmap: // greener left -> right; today (bottom-right) ringed: "commit or it didn't happen"
                int[,] level = { { 1, 2, 3 }, { 1, 3, 4 }, { 2, 3, 4 } };
                for (int r = 0; r < 3; r++)
                for (int c = 0; c < 3; c++)
                {
                    if (r == 2 && c == 2) continue;
                    Box(HeatDark[level[r, c]], 14 + c * 60, 14 + r * 60, 44, 44, 18);
                }
                Box(HeatDark[4], 134, 134, 44, 44, 18);
                using (var pen = new Pen(HeatDark[4], 7))
                    g.DrawRoundedRectangle(pen, new RectangleF(124.5f, 124.5f, 63, 63), new SizeF(30, 30));
                break;
            case IconKind.Quotas: // three quotas draining green -> amber -> red: "tokens until I have to think"
                (string sev, float len)[] bars = [("good", 1f), ("warning", 0.58f), ("attention", 0.2f)];
                for (int i = 0; i < 3; i++)
                {
                    float y = 30 + i * 50;
                    Box(track, 14, y, 164, 32, 32);
                    Box(Status[bars[i].sev], 14, y, Math.Max(32, 164 * bars[i].len), 32, 32);
                }
                break;
            default: // provider: one heatmap row over one draining bar, the two widgets in one mark
                for (int c = 0; c < 3; c++) Box(HeatDark[2 + c], 14 + c * 60, 26, 44, 44, 18);
                Box(track, 14, 118, 164, 40, 40);
                Box(Status["warning"], 14, 118, 96, 40, 40);
                break;
        }
        return bmp;
    }

    static Color Hex(string s) => ColorTranslator.FromHtml(s);
    static Color Rgba(int r, int g, int b, int a) => Color.FromArgb(a, r, g, b);

    // Palette canvas: shapes are filled with 1 full + 3 partial-coverage entries per color for smooth edges.
    sealed class Canvas(int w, int h)
    {
        readonly byte[] px = new byte[w * h];
        readonly List<Color> palette = [Color.Transparent];

        byte Entry(Color c)
        {
            int i = palette.IndexOf(c);
            if (i < 0) { palette.Add(c); i = palette.Count - 1; }
            return (byte)i;
        }

        // Coverage of a pixel center inside a rounded rect, sampled 4x4.
        static double Cover(double px, double py, int x, int y, int rw, int rh, int r)
        {
            int inside = 0;
            for (int sy = 0; sy < 4; sy++)
            for (int sx = 0; sx < 4; sx++)
            {
                double fx = px + (sx + 0.5) / 4 - x, fy = py + (sy + 0.5) / 4 - y;
                if (fx < 0 || fy < 0 || fx > rw || fy > rh) continue;
                double cx = Math.Clamp(fx, r, rw - r), cy = Math.Clamp(fy, r, rh - r);
                if ((fx - cx) * (fx - cx) + (fy - cy) * (fy - cy) <= r * r) inside++;
            }
            return inside / 16.0;
        }

        void Paint(int x, int y, int rw, int rh, Func<int, int, double> cover, Color c)
        {
            for (int py = Math.Max(0, y); py < Math.Min(h, y + rh); py++)
            for (int pxl = Math.Max(0, x); pxl < Math.Min(w, x + rw); pxl++)
            {
                double k = cover(pxl, py);
                if (k <= 0) continue;
                double step = Math.Round(k * 4) / 4; // quantize alpha to keep the palette tiny
                if (step <= 0) continue;
                px[py * w + pxl] = Entry(Color.FromArgb((int)Math.Round(c.A * step), c.R, c.G, c.B));
            }
        }

        public void RoundRect(int x, int y, int rw, int rh, int r, Color c) =>
            Paint(x, y, rw, rh, (px, py) => Cover(px, py, x, y, rw, rh, r), c);

        public void Ring(int x, int y, int rw, int rh, int r, int t, Color c) =>
            Paint(x, y, rw, rh, (px, py) => Cover(px, py, x, y, rw, rh, r) - Cover(px, py, x + t, y + t, rw - 2 * t, rh - 2 * t, Math.Max(0, r - t)), c);

        // Minimal PNG writer: color type 3 (palette) + tRNS alpha, filter 0, zlib-compressed.
        public byte[] Png()
        {
            using var ms = new MemoryStream();
            ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);
            var ihdr = new byte[13];
            BE(ihdr, 0, w); BE(ihdr, 4, h);
            ihdr[8] = 8; ihdr[9] = 3; // 8-bit indexed
            Chunk(ms, "IHDR", ihdr);
            Chunk(ms, "PLTE", palette.SelectMany(c => new[] { c.R, c.G, c.B }).ToArray());
            Chunk(ms, "tRNS", palette.Select(c => c.A).ToArray());
            using (var raw = new MemoryStream())
            {
                using (var z = new ZLibStream(raw, CompressionLevel.SmallestSize, leaveOpen: true))
                    for (int y = 0; y < h; y++) { z.WriteByte(0); z.Write(px, y * w, w); }
                Chunk(ms, "IDAT", raw.ToArray());
            }
            Chunk(ms, "IEND", []);
            return ms.ToArray();
        }

        static void BE(byte[] b, int o, int v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

        static void Chunk(Stream s, string type, byte[] data)
        {
            var len = new byte[4]; BE(len, 0, data.Length); s.Write(len);
            var body = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
            s.Write(body);
            var crc = new byte[4]; BE(crc, 0, (int)Crc(body)); s.Write(crc);
        }

        static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
        {
            uint c = (uint)n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            return c;
        }).ToArray();

        static uint Crc(byte[] b)
        {
            uint c = 0xFFFFFFFF;
            foreach (var x in b) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFF;
        }
    }
}
