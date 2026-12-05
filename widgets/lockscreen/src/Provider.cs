using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Microsoft.Windows.Widgets.Providers;

namespace LockWidgets;

// One COM server for both widgets. Data is fetched every 2 minutes (and immediately on session lock / resume);
// while a widget is on screen (host Activate..Deactivate) its "Refresh in Ns" line is re-pushed every second.
sealed class Provider : IWidgetProvider
{
    public static readonly Guid Clsid = new("6a7aaf87-d880-47cb-b566-2e7c45339df6"); // = AppxManifest.xml
    public static readonly ManualResetEvent Exit = new(false);
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);

    static readonly ConcurrentDictionary<string, string> Widgets = new(); // widget id -> definition id
    static readonly ConcurrentDictionary<string, byte> Active = new();     // widgets the host is showing now
    static readonly ConcurrentDictionary<string, (Snapshot snap, string template, JsonObject data)> CardCache = new();
    static readonly SemaphoreSlim Gate = new(1, 1);
    static Snapshot snapshot = Store.Load();
    static DateTimeOffset nextFetch = DateTimeOffset.UtcNow;
    static volatile bool fetching;
    static System.Threading.Timer? fetchTimer, tickTimer;

    public Provider()
    {
        // GetWidgetInfos() returns null (not empty) while nothing is pinned, i.e. on first activation.
        foreach (var info in WidgetManager.GetDefault().GetWidgetInfos() ?? [])
            Widgets[info.WidgetContext.Id] = info.WidgetContext.DefinitionId;
        if (Interlocked.CompareExchange(ref fetchTimer, new(_ => Fetch()), null) is null)
        {
            fetchTimer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan); // Fetch() re-arms itself
            // ponytail: 1s tick only pushes to widgets currently on screen; idle cost is one no-op timer callback.
            tickTimer = new(_ => { foreach (var id in Active.Keys) if (Widgets.TryGetValue(id, out var def)) Push(id, def); },
                null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            SystemEvents.SessionSwitch += (_, e) => { if (e.Reason == SessionSwitchReason.SessionLock) Fetch(); };
            SystemEvents.PowerModeChanged += (_, e) => { if (e.Mode == PowerModes.Resume) Fetch(); };
        }
    }

    public void CreateWidget(WidgetContext ctx)
    {
        Widgets[ctx.Id] = ctx.DefinitionId;
        Push(ctx.Id, ctx.DefinitionId);
    }

    public void DeleteWidget(string widgetId, string customState)
    {
        Widgets.TryRemove(widgetId, out _);
        Active.TryRemove(widgetId, out _);
        if (Widgets.IsEmpty) Exit.Set();
    }

    public void Activate(WidgetContext ctx)
    {
        Widgets[ctx.Id] = ctx.DefinitionId;
        Active[ctx.Id] = 0;
        if (DateTimeOffset.UtcNow - snapshot.FetchedAt >= Interval) Fetch(); else Push(ctx.Id, ctx.DefinitionId);
    }

    public void Deactivate(string widgetId) => Active.TryRemove(widgetId, out _);
    public void OnActionInvoked(WidgetActionInvokedArgs args) { } // lock screen widgets are non-interactive
    public void OnWidgetContextChanged(WidgetContextChangedArgs args) => Push(args.WidgetContext.Id, args.WidgetContext.DefinitionId);

    static async void Fetch()
    {
        if (!await Gate.WaitAsync(0)) return; // one fetch at a time
        try
        {
            fetching = true;
            PushAll(); // show "Refreshing…"
            snapshot = await Collector.Collect(snapshot);
            Store.Save(snapshot);
        }
        catch (Exception e) { Log.Error("fetch", e); }
        finally
        {
            fetching = false;
            nextFetch = DateTimeOffset.UtcNow + Interval;
            fetchTimer?.Change(Interval, Timeout.InfiniteTimeSpan);
            Gate.Release();
            PushAll();
        }
    }

    static void PushAll()
    {
        foreach (var (id, def) in Widgets) Push(id, def);
    }

    static void Push(string widgetId, string definitionId)
    {
        try
        {
            // Card data (incl. PNG encoding) is built once per snapshot; each tick only swaps the countdown.
            var snap = snapshot;
            var card = CardCache.AddOrUpdate(definitionId,
                _ => Build(definitionId, snap),
                (_, old) => ReferenceEquals(old.snap, snap) ? old : Build(definitionId, snap));
            var secs = Math.Max(0, (int)Math.Ceiling((nextFetch - DateTimeOffset.UtcNow).TotalSeconds));
            string data;
            lock (card.data)
            {
                card.data["refresh"] = fetching ? "Refreshing…" : $"Refresh in {secs}s";
                data = card.data.ToJsonString();
            }
            WidgetManager.GetDefault().UpdateWidget(new WidgetUpdateRequestOptions(widgetId) { Template = card.template, Data = data });
        }
        catch (Exception e) { Log.Error("push", e); }
    }

    static (Snapshot, string, JsonObject) Build(string definitionId, Snapshot snap)
    {
        var (template, data) = Cards.For(definitionId, snap, DateTimeOffset.UtcNow);
        return (snap, template, JsonNode.Parse(data)!.AsObject());
    }
}
