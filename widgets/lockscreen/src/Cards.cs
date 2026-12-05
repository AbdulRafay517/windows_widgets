using System.Text.Json;

namespace LockWidgets;

// Adaptive Card template + data per widget, sized for the small card (~268x92 logical content area).
// Text is host-rendered; only the grid and hairline bars are images, each with a light and a dark variant.
static class Cards
{
    // Grid is the hero; two quiet stats stack on the right.
    const string Heatmap = """
        {"type":"AdaptiveCard","$schema":"http://adaptivecards.io/schemas/adaptive-card.json","version":"1.5","body":[
          {"type":"ColumnSet","columns":[
            {"type":"Column","width":"stretch","verticalContentAlignment":"center","items":[
              {"type":"Image","$when":"${dark != ''}","url":"${if($host.hostTheme == 'light', light, dark)}","altText":"${alt}","size":"stretch"},
              {"type":"TextBlock","$when":"${dark == ''}","text":"${empty}","size":"small","isSubtle":true,"wrap":true}]},
            {"type":"Column","width":"auto","spacing":"medium","verticalContentAlignment":"center","items":[
              {"type":"TextBlock","text":"${total}","size":"medium","weight":"bolder","isSubtle":"${stale}"},
              {"type":"TextBlock","text":"contributions","size":"small","isSubtle":true,"spacing":"none"},
              {"type":"TextBlock","text":"${streak}","size":"medium","weight":"bolder","spacing":"small","isSubtle":"${stale}"},
              {"type":"TextBlock","text":"day streak","size":"small","isSubtle":true,"spacing":"none"},
              {"type":"TextBlock","text":"${refresh}","size":"small","isSubtle":true,"spacing":"small","wrap":false}]}]}]}
        """;

    // One aligned row per provider: name column + one cell per window ("5h 91", hairline bar beneath).
    // Cells stay one line wide; the reset of the tightest window under 40% goes in the footer, left of the refresh timer.
    // ${refresh} ("Next refresh 2:43 AM") is injected by Provider after each fetch, not built here.
    const string Quotas = """
        {"type":"AdaptiveCard","$schema":"http://adaptivecards.io/schemas/adaptive-card.json","version":"1.5","body":[
          {"type":"ColumnSet","$data":"${rows}","spacing":"small","columns":[
            {"type":"Column","width":"72px","verticalContentAlignment":"center","items":[
              {"type":"TextBlock","text":"${name}","size":"small","weight":"bolder","isSubtle":"${stale}","wrap":false}]},
            {"type":"Column","$data":"${cells}","width":"stretch","items":[
              {"type":"RichTextBlock","$when":"${label != ''}","inlines":[
                {"type":"TextRun","text":"${label} ","size":"small","isSubtle":true},
                {"type":"TextRun","text":"${value}","size":"small","weight":"bolder","isSubtle":"${stale}"}]},
              {"type":"Image","$when":"${dark != ''}","url":"${if($host.hostTheme == 'light', light, dark)}","altText":"${alt}","size":"stretch","spacing":"none"}]}]},
          {"type":"ColumnSet","spacing":"small","columns":[
            {"type":"Column","width":"stretch","items":[{"type":"TextBlock","text":"${$root.reset}","size":"small","isSubtle":true,"wrap":false}]},
            {"type":"Column","width":"auto","items":[{"type":"TextBlock","text":"${$root.refresh}","size":"small","isSubtle":true,"wrap":false}]}]}]}
        """;

    const int MinCells = 3;

    record Cell(string label, string value, bool stale, string dark, string light, string alt);

    public static (string template, string data) For(string definitionId, Snapshot s, DateTimeOffset now) =>
        definitionId == "GitHub_Heatmap" ? (Heatmap, HeatmapData(s.GitHub)) : (Quotas, QuotaData(s.Quotas, now));

    static string HeatmapData(Heatmap? h) => h is null
        ? JsonSerializer.Serialize(new { dark = "", light = "", alt = "", empty = "Connect GitHub: rerun install.ps1 -GitHubToken", total = "—", streak = "—", stale = true })
        : JsonSerializer.Serialize(new
        {
            dark = Render.DataUri(Render.HeatmapPng(h, dark: true)),
            light = Render.DataUri(Render.HeatmapPng(h, dark: false)),
            alt = $"{h.Total} GitHub contributions in {Collector.Weeks} weeks, {h.Streak} day streak",
            empty = "",
            total = h.Total.ToString("N0"),
            streak = h.Streak.ToString(),
            stale = h.Stale,
        });

    static string QuotaData(Quota[] quotas, DateTimeOffset now) => JsonSerializer.Serialize(new
    {
        rows = quotas.Select(q => new { name = q.Name, stale = q.Stale, cells = Cells(q) }),
        reset = Reset(quotas, now),
    });

    // "Claude Wk ↻13h": the one reset worth knowing, or nothing while every window is above 40%.
    public static string Reset(Quota[] quotas, DateTimeOffset now) =>
        quotas.SelectMany(q => q.Windows.Where(w => w.Remaining < 40 && w.ResetAt is not null).Select(w => (q, w)))
            .OrderBy(x => x.w.Remaining)
            .Select(x => $"{x.q.Name} {x.w.Label} ↻{Short(x.w.ResetAt!.Value - now)}").FirstOrDefault() ?? "";

    static IEnumerable<Cell> Cells(Quota q)
    {
        List<Cell> cells = q.Windows.Length == 0
            ? [new Cell("no data", "", true, "", "", "")]
            : q.Windows.Select(w => new Cell(
                w.Label,
                $"{w.Remaining:0}",
                q.Stale,
                Render.DataUri(Render.BarPng(w.Remaining, q.Stale, dark: true)),
                Render.DataUri(Render.BarPng(w.Remaining, q.Stale, dark: false)),
                $"{q.Name} {w.Label}: {w.Remaining:0}% left")).ToList();
        // Empty padding cells keep every row's bars the same width.
        return cells.Concat(Enumerable.Repeat(new Cell("", "", false, "", "", ""), Math.Max(0, MinCells - cells.Count)));
    }

    // Adaptive Card semantic severity; Render maps it to the validated status colors.
    public static string Severity(double remaining) => remaining switch
    {
        > 40 => "good",
        >= 15 => "warning",
        _ => "attention",
    };

    // Single-unit countdown for tight cells: 45m, 13h, 2d.
    public static string Short(TimeSpan t) => t switch
    {
        { Ticks: <= 0 } => "now",
        { TotalDays: >= 1 } => $"{(int)Math.Round(t.TotalDays)}d",
        { TotalHours: >= 1 } => $"{(int)Math.Round(t.TotalHours)}h",
        _ => $"{Math.Max(1, (int)Math.Round(t.TotalMinutes))}m",
    };
}
