using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin.Services;

namespace Cummy.State;

/// A drying or drip change that comes due at some time.
public readonly record struct TimedEvent(BodyPart Part, bool IsDry);

/// Groups timed changes so ones that come due close together land at once (one composite, one refresh).
public static class TimerBatch
{
    /// When each event lands: from the earliest event not yet grouped, every event due within <paramref name="window"/>
    /// of it forms a group that lands at the group's latest due time. Nothing lands before its own due time.
    public static Dictionary<TimedEvent, DateTime> Landings(IEnumerable<(TimedEvent Event, DateTime Due)> events, TimeSpan window)
    {
        var sorted = events.OrderBy(e => e.Due).ToList();
        var landings = new Dictionary<TimedEvent, DateTime>();
        for (var i = 0; i < sorted.Count;)
        {
            var start = sorted[i].Due;
            var j = i;
            while (j < sorted.Count && sorted[j].Due <= start + window) j++;
            var land = sorted[j - 1].Due;
            for (var k = i; k < j; k++) landings[sorted[k].Event] = land;
            i = j;
        }
        return landings;
    }

#if DEBUG
    /// The layer-state spec's "Timed changes land together" scenarios, checked once at load in debug builds.
    public static void SelfCheck()
    {
        var now = DateTime.UtcNow;
        var window = TimeSpan.FromMinutes(2);
        var stomach = new TimedEvent(BodyPart.Stomach, false);
        var legLeft = new TimedEvent(BodyPart.LegLeft, false);
        var chest = new TimedEvent(BodyPart.Chest, true);
        var butt = new TimedEvent(BodyPart.Butt, false);

        var a = Landings([(stomach, now.AddMinutes(5)), (legLeft, now.AddMinutes(6))], window);
        var b = Landings([(chest, now.AddMinutes(3)), (butt, now.AddMinutes(4))], window);
        var c = Landings([(stomach, now.AddMinutes(2)), (legLeft, now.AddMinutes(8))], window);
        var checks = new (string Name, bool Pass)[]
        {
            ("drips a minute apart", a[stomach] == now.AddMinutes(6) && a[legLeft] == now.AddMinutes(6)),
            ("drying and a drip together", b[chest] == now.AddMinutes(4) && b[butt] == now.AddMinutes(4)),
            ("far apart", c[stomach] == now.AddMinutes(2) && c[legLeft] == now.AddMinutes(8)),
            ("never early", a.All(kv => kv.Value >= now.AddMinutes(5)) && b[chest] >= now.AddMinutes(3)),
        };
        foreach (var (name, pass) in checks)
            Plugin.Log.Debug($"TimerBatch self-check {(pass ? "passed" : "FAILED")}: {name}.");
    }
#endif
}

/// The clock for drying off and drips: each second it works out when every pending change lands
/// (<see cref="TimerBatch"/>) and lands the ones whose time has come, drying first, all in the same tick, so the
/// compositor's debounce turns them into one composite. Framework thread.
public sealed class TimedChangesService : IDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxWindow = TimeSpan.FromMinutes(2);

    private readonly Configuration config;
    private readonly LayerState layers;
    private readonly DripService drip;
    private DateTime nextCheck = DateTime.MinValue;
    private Dictionary<TimedEvent, DateTime> landings = new();

    public TimedChangesService(Configuration config, LayerState layers, DripService drip)
    {
        this.config = config;
        this.layers = layers;
        this.drip = drip;
        Plugin.Framework.Update += OnUpdate;
#if DEBUG
        TimerBatch.SelfCheck();
#endif
    }

    public void Dispose() => Plugin.Framework.Update -= OnUpdate;

    /// Changes due within this long of each other land together: 2 minutes, or half the drip interval when shorter, so
    /// drips a whole interval apart never merge.
    private TimeSpan Window
    {
        get
        {
            var half = TimeSpan.FromTicks(config.DripInterval.Ticks / 2);
            return half < MaxWindow ? half : MaxWindow;
        }
    }

    /// When <paramref name="part"/> dries off, after batching; null when it isn't drying.
    public DateTime? DryLanding(BodyPart part)
        => landings.TryGetValue(new TimedEvent(part, true), out var at) ? at : null;

    /// The parts with a drip coming, soonest first, and how long until it lands (after batching).
    public IReadOnlyList<(BodyPart Part, TimeSpan In)> DripPending()
    {
        var now = DateTime.UtcNow;
        return landings.Where(kv => !kv.Key.IsDry)
                       .OrderBy(kv => kv.Value).ThenBy(kv => kv.Key.Part)
                       .Select(kv => (kv.Key.Part, kv.Value > now ? kv.Value - now : TimeSpan.Zero))
                       .ToList();
    }

    private void OnUpdate(IFramework framework)
    {
        var now = DateTime.UtcNow;
        if (now < nextCheck) return;
        nextCheck = now + CheckInterval;
        Check(now);
    }

    private void Check(DateTime now)
    {
        drip.Refresh(now);
        landings = Compute();
        var due = landings.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList();
        if (due.Count == 0) return;

        var dries = due.Where(e => e.IsDry).Select(e => e.Part).ToList();
        var drips = due.Where(e => !e.IsDry).Select(e => e.Part).ToList();
        if (dries.Count > 0) layers.DryParts(dries);
        if (drips.Count > 0) drip.Land(drips, now);
        landings = Compute();   // the countdowns the landings restarted
    }

    private Dictionary<TimedEvent, DateTime> Compute()
    {
        var events = layers.DryDue().Select(d => (new TimedEvent(d.Part, true), d.DueUtc))
                           .Concat(drip.Due.Select(kv => (new TimedEvent(kv.Key, false), kv.Value)));
        return TimerBatch.Landings(events, Window);
    }
}
