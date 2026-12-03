using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Cummy.Ipc;
using Cummy.Proteus;
using Cummy.State;
using Cummy.ThirdParty.Proteus;
using Dalamud.Plugin.Services;
using Penumbra.Api.Enums;

namespace Cummy.Compositor;

/// Renders the layer state onto the local player's Bibo skin and publishes it through Cummy's one Penumbra mod
/// (<see cref="ManagedMod"/>: folder "Cummy", named after the character, enabled in the player's collection) -
/// Proteus's approach. Planning
/// (Penumbra/game queries) runs on the framework thread; decoding, blending and encoding run on a background task.
/// A newer state cancels a run in flight. After every manifest change we wait until Penumbra actually resolves the
/// skin to the new file before redrawing, or the redraw can load the old skin.
public sealed class CompositorService : IDisposable
{
    private const int ModPriority = ManagedMod.Priority;

    /// Bump when compositing or the shipped art changes, so cached outputs from an older build are not reused.
    private const int CompositeVersion = 10;

    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    /// How long to wait for Penumbra to serve a rewritten manifest before redrawing anyway.
    private static readonly TimeSpan LiveTimeout = TimeSpan.FromSeconds(3);

    /// How long an in-place refresh has to load the new texture before the character is redrawn instead.
    private static readonly TimeSpan VerifyTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan VerifyPoll = TimeSpan.FromMilliseconds(250);

    /// How often a run held for an emote checks whether the emote ended.
    private static readonly TimeSpan HoldPoll = TimeSpan.FromMilliseconds(500);

    /// While our overlay is published, Penumbra answers every skin path with our own file, so a skin mod the wearer
    /// switched to is invisible. On a mod-setting change we empty the mod, let Penumbra rebuild, and read the real
    /// upstream (Proteus's "prime"). How long to wait for Penumbra to stop answering with our file.
    private static readonly TimeSpan ProbeSettle = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);


    /// Cached skins and overlays are released after this long without a composite (they hold a few hundred MB).
    private static readonly TimeSpan CacheIdle = TimeSpan.FromMinutes(10);

    /// Vanilla face textures are 256×512: too small for facial art, so face bases are upscaled to at least this width.
    private const int MinFaceWidth = 1024;

    /// The body-skin materials (Bibo, gen3, gen2/vanilla, Eve): Proteus' own BodySuffixes. Other materials under the body
    /// folder (pubes, piercings, nails) have no diffuse or another texture layout, and Proteus warns on each one.
    private static readonly string[] BodySkinSuffixes = ["_bibo.mtrl", "_b.mtrl", "_a.mtrl", "_eve.mtrl"];

    private static readonly Regex BodyMaterial = new(@"^chara/human/c\d{4}/obj/body/b\d{4}/material/.*\.mtrl$",
                                                     RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FaceMaterial = new(@"^chara/human/(c\d{4})/obj/face/(f\d{4})/material/[^/]*_fac_[^/]*\.mtrl$",
                                                     RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Gloss tuning (layer-look design D7). Mask red = specular, green = roughness (lower is shinier); a Bibo skin sits
    // at about 232 / 58, so the target is well past it. Its strength and the skin-tone suppression come from the
    // wearer's layer look. Blue is the skin's own (153 on Bibo), kept under layers.
    internal const byte GlossSpecular = 255;
    internal const byte GlossRoughness = 16;
    internal const byte SkinMaskBlue = 153;

    private enum SlotKind { Diffuse, Normal, Mask }

    /// <see cref="Stamp"/> identifies the upstream file's content (path, size, write time): the skin cache key.
    private sealed record Slot(SlotKind Kind, string GamePath, string? Upstream, string Stamp, string OutFile);

    /// A face material's model: maps face-paint-layout art onto that face's texture (FaceBaker).
    private sealed record FacePlan(string ModelPath, string? ModelDisk, string Stamp);

    /// One material to composite: its textures, the layered parts that go onto it, and for a face its model.
    private sealed record MaterialPlan(Slot? Diffuse, Slot? Normal, Slot? Mask, IReadOnlyList<BodyPart> Parts, FacePlan? Face)
    {
        public IEnumerable<Slot> Slots => new[] { Diffuse, Normal, Mask }.Where(s => s != null)!;
    }

    /// <see cref="Sources"/> holds layered parts only; <see cref="PluginSources"/> every planned part's plugin
    /// overlays (bottom first, with opacity 1-100), painted over the part's own layer.
    private sealed record Plan(
        Guid Collection, IReadOnlyList<BodyPart> Parts, IReadOnlyDictionary<BodyPart, OverlaySource> Sources,
        IReadOnlyDictionary<BodyPart, LayerLook> Looks, IReadOnlyDictionary<BodyPart, IReadOnlyList<(OverlaySource Source, int Opacity)>> PluginSources,
        IReadOnlyList<MaterialPlan> Materials, string Signature, IReadOnlySet<string> ReadPaths);

    /// Waiting for Penumbra to serve (or stop serving) our file for <see cref="GamePath"/>, then show the change: in place
    /// when <see cref="InPlace"/> (body textures only), else with a redraw.
    private sealed record PendingLive(string GamePath, string? ExpectedFile, DateTime Deadline, bool InPlace);

    /// After an in-place refresh: waiting for the character to load <see cref="ExpectedFile"/> for <see cref="GamePath"/>
    /// (or, when null, anything but our own output), else redraw at <see cref="Deadline"/>.
    private sealed record PendingVerify(string GamePath, string? ExpectedFile, DateTime Deadline);

    private readonly PenumbraIpc penumbra;
    private readonly LayerState layers;
    private readonly IDataManager data;
    private readonly OverlaySources overlaySources;
    private readonly CompositeCache cache;
    /// Art changes whose cached overlays could not be freed at once because a composite held the cache.
    private readonly ConcurrentQueue<OverlayTarget> staleArt = new();
    /// Plugin overlay art no longer used, freed the same way.
    private readonly ConcurrentQueue<string> staleStamps = new();
    private readonly PluginOverlays pluginOverlays;
    private readonly ManagedMod managedMod;

    // Known once Penumbra reports its mod root.
    private string? modDir;
    private string? outDir;
    private UpstreamResolver? upstream;
    private bool legacyCleanupDone;

    private DateTime? dueAt;
    private CancellationTokenSource? running;
    private PendingLive? pendingLive;
    private PendingVerify? pendingVerify;
    private DateTime nextVerifyCheck;
    /// Face texture game paths the published composite redirects: changing one needs a redraw (faces aren't gear).
    private HashSet<string> publishedFacePaths = new(StringComparer.OrdinalIgnoreCase);
    private bool lastUnpublishedHadFace;

    /// A scheduled run was asked for by something other than drying or drips (design D2); without it, the run waits
    /// while the wearer is emoting.
    private bool pendingUrgent;
    /// Set by <see cref="LayerState.PartsChanged"/> for the <see cref="LayerState.Changed"/> that follows it.
    private bool nextChangeTimerOnly;
    private bool holding;

    /// Collection the managed mod currently carries redirects for (null = manifest empty).
    private Guid? publishedCollection;
    private Dictionary<string, string> publishedFiles = new(StringComparer.OrdinalIgnoreCase);
    private string? lastUnpublishedPath;
    private string? lastSignature;
    /// Game paths the published composite reads (materials, face models, textures; lower case): a mod-setting change
    /// matters only when the changed mod can redirect one of them.
    private IReadOnlySet<string> lastReadPaths = new HashSet<string>();

    /// Mod-setting changes since the last plan, judged before deciding to probe (design D2).
    private readonly List<(ModSettingChange Change, string Mod)> pendingChanges = new();
    /// Each mod's effective settings (temporary ones included) in <see cref="snapshotCollection"/>, as last seen, so a
    /// change that re-applies the same values is ignored (design D3). Null until first read.
    private Dictionary<string, string>? settingsSnapshot;
    private Guid? snapshotCollection;
    private readonly ModPathIndex modPaths = new();

    private bool warnedBibo;
    private bool warnedPenumbra;
    private bool warnedStacked;

    private bool probeRequested;
    private DateTime? probeStartedAt;

    /// Last run's outcome for the main window.
    public string Status { get; private set; } = "Idle";

    /// Who composites body layers: Proteus (as an overlay pack) or Cummy itself. Null until first planned.
    public bool? BodyViaProteus { get; private set; }

    /// The overlay pack's state in Proteus mode, for the main window.
    public string? ProteusStatus { get; private set; }

    private readonly Configuration configuration;
    private readonly ProteusIpc proteus;
    private readonly GlamourerIpc glamourer;
    private readonly OverlayPackService pack;

    public CompositorService(PenumbraIpc penumbra, LayerState layers, IDataManager data, OverlaySources overlaySources,
                             Configuration configuration, ProteusIpc proteus, PluginOverlays pluginOverlays,
                             ManagedMod managedMod, GlamourerIpc glamourer)
    {
        this.managedMod = managedMod;
        this.glamourer = glamourer;
        this.pluginOverlays = pluginOverlays;
        this.penumbra = penumbra;
        this.layers = layers;
        this.data = data;
        this.overlaySources = overlaySources;
        this.configuration = configuration;
        this.proteus = proteus;
        cache = new CompositeCache(overlaySources.RegionMapPath);
        pack = new OverlayPackService(penumbra, proteus, overlaySources, cache, configuration, layers, pluginOverlays,
                                      managedMod);

        // Older builds wrote their textures here and published a temporary mod; both are superseded.
        try
        {
            var legacy = Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "out");
            if (Directory.Exists(legacy)) Directory.Delete(legacy, recursive: true);
        }
        catch { /* best effort */ }

        layers.PartsChanged += OnPartsChanged;
        layers.Changed += OnLayersChanged;
        overlaySources.Changed += OnOverlayChanged;
        pluginOverlays.Changed += OnPluginOverlaysChanged;
        proteus.AvailabilityChanged += Schedule;
        penumbra.Ready += Schedule;
        penumbra.ModSettingsChanged += OnModSettingsChanged;
        penumbra.PlayerRedrawn += Schedule;
        Plugin.ClientState.Logout += OnLogout;
        Plugin.Framework.Update += OnUpdate;

        Schedule();
    }

    public void Dispose()
    {
        layers.PartsChanged -= OnPartsChanged;
        layers.Changed -= OnLayersChanged;
        overlaySources.Changed -= OnOverlayChanged;
        pluginOverlays.Changed -= OnPluginOverlaysChanged;
        proteus.AvailabilityChanged -= Schedule;
        penumbra.Ready -= Schedule;
        penumbra.ModSettingsChanged -= OnModSettingsChanged;
        penumbra.PlayerRedrawn -= Schedule;
        Plugin.ClientState.Logout -= OnLogout;
        Plugin.Framework.Update -= OnUpdate;

        running?.Cancel();
        pendingLive = null;
        pendingVerify = null;
        // Leave the managed mod empty so the skin is bare while the plugin is off.
        if (Unpublish()) penumbra.RedrawPlayer();
    }

    private void Note(string text)
    {
        Plugin.Log.Information(text);
    }

    private void OnPartsChanged(IReadOnlyList<PartDelta> deltas, LayerChange change)
        => nextChangeTimerOnly = change.Cause is ChangeCause.Dry or ChangeCause.Drip;

    private void OnLayersChanged()
    {
        warnedBibo = false;
        warnedPenumbra = false;
        // Login raises Changed without PartsChanged: urgent.
        Schedule(urgent: !nextChangeTimerOnly);
        nextChangeTimerOnly = false;
    }

    /// Re-plan soon (debounced). Anything but drying and drips is urgent: it is shown even while the wearer is emoting.
    public void Schedule() => Schedule(urgent: true);

    private void Schedule(bool urgent)
    {
        if (urgent) pendingUrgent = true;
        dueAt = DateTime.UtcNow + Debounce;
    }

    /// The wearer changed some custom art. Recomposite; the plan signature carries each layered part's art, so this
    /// republishes only when a layered part's art changed.
    private void OnOverlayChanged(OverlayTarget target)
    {
        Note($"{target.DisplayName} overlay art changed.");
        if (Monitor.TryEnter(cache.Lock))
        {
            try
            {
                cache.Forget(target);
            }
            finally
            {
                Monitor.Exit(cache.Lock);
            }
        }
        else
        {
            staleArt.Enqueue(target);   // freed by the next composite
        }
        Schedule();
    }

    /// Another plugin's overlays changed: recomposite, freeing the art of one that was replaced or removed.
    private void OnPluginOverlaysChanged(string? staleStamp)
    {
        if (staleStamp != null)
        {
            if (Monitor.TryEnter(cache.Lock))
            {
                try
                {
                    cache.ForgetStamp(staleStamp);
                }
                finally
                {
                    Monitor.Exit(cache.Lock);
                }
            }
            else
            {
                staleStamps.Enqueue(staleStamp);
            }
        }
        Schedule();
    }

    private void ScheduleRetry() => dueAt = DateTime.UtcNow + RetryDelay;

    private void OnModSettingsChanged(ModSettingChange change, Guid collection, string mod)
    {
        // Only the collection we publish into (or, before the first publish, any) can change the wearer's skin.
        if (publishedCollection is { } published && published != collection) return;
        // Judged in Start (design D2): the debounce merges bursts, and the plan's paths live on the framework thread.
        lock (pendingChanges) pendingChanges.Add((change, mod));
        Schedule();
    }

    /// Drains the queued mod-setting changes and tells whether any of them can have changed the skin under the
    /// published composite: its settings really changed (or it was edited) and it can redirect a path the composite
    /// reads. Anything that can't be judged counts as relevant.
    private bool TakeRelevantChange(Guid collection)
    {
        List<(ModSettingChange Change, string Mod)> changes;
        lock (pendingChanges)
        {
            if (pendingChanges.Count == 0) return false;
            changes = pendingChanges.ToList();
            pendingChanges.Clear();
        }
        // Nothing published yet: Start plans anyway and the signature covers the rest.
        if (publishedCollection == null) return false;

        if (snapshotCollection != collection) settingsSnapshot = null;
        var relevant = false;
        // One verdict per mod and change type: a burst often repeats the same mod.
        foreach (var (change, mod) in changes.Distinct())
            if (IsRelevant(change, mod, collection))
                relevant = true;   // keep going: every entry updates the snapshot
        return relevant;
    }

    private bool IsRelevant(ModSettingChange change, string mod, Guid collection)
    {
        if (mod.Length == 0 || change is ModSettingChange.MultiInheritance or ModSettingChange.MultiEnableState)
        {
            Note($"Mod settings changed ({change}) for several mods - re-reading the skin underneath.");
            return true;
        }

        if (change == ModSettingChange.Edited)
        {
            modPaths.Invalidate(mod);   // its files changed, not its settings
        }
        else
        {
            // Same-value dedupe (B).
            if (penumbra.GetEffectiveModSettings(collection, mod) is not { } now)
            {
                Note($"Can't read {mod}'s settings after a {change} change - re-reading the skin underneath.");
                return true;
            }
            var key = SettingsKey(now.Enabled, now.Priority, now.Options);
            var known = settingsSnapshot != null;
            var old = known && settingsSnapshot!.TryGetValue(mod, out var was) ? was : SettingsKey(false, 0, new());
            if (known && old == key)
            {
                Plugin.Log.Debug($"Ignored {change}:{mod} - settings unchanged.");
                return false;
            }
            if (settingsSnapshot != null) settingsSnapshot[mod] = key;
        }

        // Relevance (A).
        var paths = penumbra.GetModFolder(mod) is { } folder ? modPaths.Paths(mod, folder) : null;
        if (paths == null || lastReadPaths.Count == 0)
        {
            Note($"{mod} changed ({change}) and its files can't be checked - re-reading the skin underneath.");
            return true;
        }
        if (!paths.Overlaps(lastReadPaths))
        {
            Plugin.Log.Debug($"Ignored {change}:{mod} - provides none of {lastReadPaths.Count} composited paths.");
            return false;
        }
        Note($"{mod} changed ({change}) and redirects a file under your layers - re-reading the skin underneath.");
        return true;
    }

    private static string SettingsKey(bool enabled, int priority, Dictionary<string, List<string>> options)
        => $"{enabled}|{priority}|" + string.Join(";", options.OrderBy(g => g.Key, StringComparer.Ordinal)
                                                              .Select(g => g.Key + "=" + string.Join(",", g.Value.Order(StringComparer.Ordinal))));

    /// Re-reads every mod's effective settings in <paramref name="collection"/> as the baseline for the dedupe.
    private void RefreshSettingsSnapshot(Guid collection)
    {
        var all = penumbra.GetAllEffectiveModSettings(collection);
        snapshotCollection = collection;
        settingsSnapshot = all?.ToDictionary(kv => kv.Key, kv => SettingsKey(kv.Value.Enabled, kv.Value.Priority, kv.Value.Options),
                                             StringComparer.OrdinalIgnoreCase);
        Plugin.Log.Debug(settingsSnapshot == null
            ? "Couldn't read the collection's mod settings; every mod-setting change will re-read the skin."
            : $"Mod settings snapshot: {settingsSnapshot.Count} mod(s).");
    }

    private void OnLogout(int type, int code)
    {
        running?.Cancel();
        pendingLive = null;
        pendingVerify = null;
        Unpublish();
        lastSignature = null;
        ReleaseCache("logged out");
    }

    /// Drops cached skins and overlays unless a composite is using them right now.
    private void ReleaseCache(string why)
    {
        if (cache.IsEmpty || !Monitor.TryEnter(cache.Lock)) return;
        try
        {
            cache.Clear();
            Note($"Released cached skin and overlays ({why}).");
        }
        finally
        {
            Monitor.Exit(cache.Lock);
        }
    }

    private void OnUpdate(IFramework framework)
    {
        if (!cache.IsEmpty && DateTime.UtcNow - cache.LastUsedUtc > CacheIdle)
            ReleaseCache($"idle for {CacheIdle.TotalMinutes:0} minutes");

        if (pendingLive != null)
        {
            PollLive();
            return;   // nothing else runs until Penumbra has caught up with the last manifest
        }
        if (pendingVerify != null)
        {
            PollVerify();
            return;   // nor until an in-place refresh has shown (or a redraw replaced it)
        }
        if (dueAt is not { } due || DateTime.UtcNow < due) return;
        // Drying and drips wait while the wearer is emoting, so the animation isn't restarted (design D3).
        if (!pendingUrgent && EmoteGate.IsBusy())
        {
            if (!holding) Note("Holding timer changes while emoting.");
            holding = true;
            dueAt = DateTime.UtcNow + HoldPoll;
            return;
        }
        if (holding) Note("Emote ended - showing the held timer changes.");
        holding = false;
        Plugin.Log.Debug($"Compositor run ({(pendingUrgent ? "urgent" : "timers only")}).");
        pendingUrgent = false;
        dueAt = null;
        if (!Plugin.ClientState.IsLoggedIn || Plugin.ObjectTable.LocalPlayer == null)
        {
            if (Plugin.ClientState.IsLoggedIn) ScheduleRetry();
            return;
        }
        try
        {
            Start();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Composite planning failed.");
            Status = "Failed: " + ex.Message;
            Note(Status);
        }
    }

    // ── Planning (framework thread) ──────────────────────────────────────────

    private void Start()
    {
        // Layered parts, and parts another plugin's overlay covers (shown even where nothing is layered).
        var layered = layers.Snapshot();
        var covered = pluginOverlays.Parts();
        var parts = BodyParts.PaintOrder.Where(p => layered.Contains(p) || covered.Contains(p)).ToList();
        var bodyParts = parts.Where(p => !p.IsFacial()).ToList();
        var faceParts = parts.Where(p => p.IsFacial()).ToList();

        if (!penumbra.IsAvailable)
        {
            Status = "Waiting for Penumbra";
            if (parts.Count > 0 && !warnedPenumbra)
            {
                warnedPenumbra = true;
                Notifier.Error("Penumbra isn't available - your layers will show once it loads.");
            }
            return;
        }

        if (!EnsureManagedMod())
        {
            Status = "Can't set up the Cummy mod in Penumbra";
            ScheduleRetry();
            return;
        }
        // The one mod is named after whoever is logged in.
        if (Plugin.ObjectTable.LocalPlayer is { } me)
            managedMod.SetOwner(me.Name.TextValue, me.HomeWorld.Value.Name.ExtractText());

        if (penumbra.GetPlayerCollectionId() is not { } collection)
        {
            ScheduleRetry();
            return;
        }
        if (!legacyCleanupDone)
        {
            legacyCleanupDone = true;
            penumbra.RemoveLegacyTemporaryMod(collection);
        }

        // With Proteus loaded, body layers go through it as an overlay pack so the two never compete for the skin
        // textures; facial layers stay with Cummy either way.
        var viaProteus = proteus.Refresh() && !configuration.UseOwnCompositorWithProteus;
        if (viaProteus != BodyViaProteus)
        {
            if (BodyViaProteus == true) pack.Clear(collection);
            if (BodyViaProteus != null) Note(viaProteus ? "Body layers now go through Proteus." : "Body layers now use Cummy's own compositor.");
            BodyViaProteus = viaProteus;
            ProteusStatus = null;
            lastSignature = null;   // re-plan: body layers move between paths
        }
        if (viaProteus)
        {
            var active = penumbra.GetActivePlayerMaterialPaths();
            var bodyMaterials = active?.Where(m => BodyMaterial.IsMatch(m)
                                                   && BodySkinSuffixes.Any(s => m.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
                                      .OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList() ?? [];
            if (bodyParts.Count > 0 && bodyMaterials.Count == 0)
            {
                ProteusStatus = "Waiting for your character to finish loading";
                ScheduleRetry();
            }
            else
            {
                ProteusStatus = pack.Apply(collection, layered.Where(p => !p.IsFacial()).ToList(), bodyMaterials);
            }
            bodyParts = [];   // Cummy composites only the face
            parts = faceParts;
        }

        if (parts.Count == 0)
        {
            lock (pendingChanges) pendingChanges.Clear();
            running?.Cancel();
            lastSignature = "empty";
            Status = "Clean";
            if (Unpublish())
            {
                Note("All clean - emptied the Cummy mod.");
                RedrawWhenLive(lastUnpublishedPath, null, inPlace: !lastUnpublishedHadFace);
            }
            Prune();
            return;
        }

        if (TakeRelevantChange(collection)) probeRequested = true;
        if (probeRequested && publishedCollection != null)
        {
            // Empty the mod (no redraw: the loaded textures stay on screen) so the next plan sees the wearer's
            // real skin; Publish puts it back.
            probeRequested = false;
            probeStartedAt = DateTime.UtcNow;
            running?.Cancel();
            Unpublish();
            dueAt = DateTime.UtcNow + ProbeSettle;
            Status = "Checking your skin...";
            return;
        }
        probeRequested = false;

        var materials = penumbra.GetActivePlayerMaterialPaths();
        if (materials == null || !materials.Any(m => m.Contains("chara/human/", StringComparison.OrdinalIgnoreCase)))
        {
            // Mid-redraw or still loading: no body materials yet. Not the same as "not on Bibo".
            Status = "Waiting for your character to finish loading";
            ScheduleRetry();
            return;
        }

        // Body parts go onto the Bibo body; facial parts onto the face, whatever the body.
        var bibo = bodyParts.Count == 0 ? [] : materials.Where(m => m.EndsWith("_bibo.mtrl", StringComparison.OrdinalIgnoreCase))
                                                       .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
                                                       .ToList();
        var faces = faceParts.Count == 0 ? [] : materials.Where(m => FaceMaterial.IsMatch(m))
                                                        .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
                                                        .ToList();
        var noBibo = bodyParts.Count > 0 && bibo.Count == 0;
        if (noBibo)
        {
            Note($"No *_bibo.mtrl among {materials.Count} loaded materials - not showing body layers.");
            if (!warnedBibo)
            {
                warnedBibo = true;
                Notifier.Error(faceParts.Count > 0
                    ? "A Bibo body is required to show body layers - your facial layers still show."
                    : "A Bibo body is required to show layers - they'll appear when you're on one.");
            }
        }
        if (faceParts.Count > 0 && faces.Count == 0)
            Note($"No face material among {materials.Count} loaded materials - not showing facial layers.");
        if (bibo.Count == 0 && faces.Count == 0)
        {
            running?.Cancel();
            if (Unpublish()) RedrawWhenLive(lastUnpublishedPath, null, inPlace: !lastUnpublishedHadFace);
            lastSignature = noBibo ? "no-bibo" : "no-face";
            Status = noBibo ? "No Bibo body" : "No face found";
            return;
        }

        upstream!.UsedFallback = false;
        upstream.HiddenByStacked = false;
        upstream.StackedAbove = penumbra.GetEnabledModPriority(collection, "Proteus") is >= ModPriority;
        var plan = BuildPlan(collection, parts, [(bibo, bodyParts, false), (faces, faceParts, true)]);
        if (probeStartedAt is { } probing)
        {
            if (upstream.UsedFallback && DateTime.UtcNow - probing < ProbeTimeout)
            {
                dueAt = DateTime.UtcNow + TimeSpan.FromMilliseconds(250);   // Penumbra is still rebuilding
                return;
            }
            probeStartedAt = null;
        }
        if (upstream.HiddenByStacked && !warnedStacked)
        {
            warnedStacked = true;
            Notifier.Error($"Proteus has a higher Penumbra priority than Cummy ({ModPriority}), so Cummy can't see your skin "
                         + "underneath it and is using the game's skin. Set Proteus below Cummy and turn off its "
                         + "\"Auto-raise mod priority\" so your skin and tattoos show under your layers.");
        }
        if (plan.Materials.Count == 0)
        {
            Status = "No usable skin textures";
            Note($"{string.Join(", ", bibo.Concat(faces))}: no diffuse/normal/mask texture could be read.");
            Plugin.Log.Warning("No body or face material with usable diffuse/normal/mask textures was found.");
            return;
        }
        if (plan.Signature == lastSignature && publishedCollection == collection)
            return;   // nothing that feeds the composite has changed (also stops redraw echo loops)

        running?.Cancel();
        var cts = new CancellationTokenSource();
        running = cts;
        Status = "Compositing...";
        Note($"Compositing {string.Join(", ", parts.Select(p => p.DisplayName()))} onto {string.Join(", ", bibo.Concat(faces).Select(Path.GetFileName))}.");
        Task.Run(() => Execute(plan, cts.Token), cts.Token).ContinueWith(t =>
        {
            if (cts.IsCancellationRequested) return;
            if (t.IsFaulted)
            {
                Plugin.Log.Error(t.Exception!, "Composite failed.");
                Plugin.Framework.RunOnFrameworkThread(() =>
                {
                    Status = "Failed: " + t.Exception!.InnerException?.Message;
                    Note(Status);
                });
                return;
            }
            Plugin.Framework.RunOnFrameworkThread(() => Publish(plan, t.Result, cts));
        });
    }

    /// <paramref name="groups"/>: materials with the parts that go onto them (body parts onto Bibo materials, facial
    /// parts onto face materials).
    private Plan BuildPlan(Guid collection, IReadOnlyList<BodyPart> parts,
                           IEnumerable<(List<string> Materials, List<BodyPart> Parts, bool Face)> groups)
    {
        // Each part's art and look are part of what the output depends on; shipped art with the default look keeps the
        // plain id (and file names).
        var sources = parts.Where(layers.IsLayered).ToDictionary(p => p, p => overlaySources.Resolve(p, layers.Stage(p)));
        var looks = parts.ToDictionary(p => p, configuration.ResolveLook);
        var plugins = parts.ToDictionary(p => p, pluginOverlays.SourcesFor);
        string OwnKey(BodyPart p) => !sources.TryGetValue(p, out var s)
            ? $"{p.Id()}!"   // not layered: only plugin overlays
            : (s.Origin == OverlayOrigin.Shipped ? p.Id() : $"{p.Id()}={s.Stamp}")
              + (s.Stage is > 0 and < BodyParts.MaxStages ? $"@{s.Stage}" : "")
              + (looks[p].IsDefault ? "" : $"~{looks[p].Key}");
        string KeyOf(IEnumerable<BodyPart> ps) => string.Join(",", ps.Select(p =>
            OwnKey(p) + string.Concat(plugins[p].Select(x => $"+{x.Source.Stamp}%{x.Opacity}"))));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plans = new List<MaterialPlan>();
        var signature = new StringBuilder($"v{CompositeVersion}|{KeyOf(parts)}");
        var readPaths = new HashSet<string>();

        foreach (var (materials, groupParts, isFace) in groups)
        foreach (var mtrl in materials)
        {
            // A material's outputs depend only on the parts that go onto it, so toggling a facial part never
            // rebuilds (or renames) the body textures, and the other way round.
            var partsKey = KeyOf(groupParts);
            FacePlan? face = null;
            if (isFace)
            {
                if (FaceMaterial.Match(mtrl) is not { Success: true } m) continue;
                var model = $"chara/human/{m.Groups[1].Value}/obj/face/{m.Groups[2].Value}/model/{m.Groups[1].Value}{m.Groups[2].Value}_fac.mdl";
                var modelDisk = penumbra.ResolvePlayer(model);
                var modelStamp = modelDisk != null && File.Exists(modelDisk)
                    ? $"{modelDisk}|{new FileInfo(modelDisk).Length}|{File.GetLastWriteTimeUtc(modelDisk).Ticks}"
                    : "game";
                face = new FacePlan(model, modelDisk, modelStamp);
                readPaths.Add(ModPathIndex.Normalize(model));
                partsKey += $"|face:{model}|{modelStamp}";
            }

            readPaths.Add(ModPathIndex.Normalize(mtrl));
            var mtrlDisk = penumbra.ResolvePlayer(mtrl);
            var bytes = TexIo.LoadRawFile(data, mtrlDisk, mtrl);
            if (bytes == null) continue;
            var paths = TexIo.ParseMtrlTextures(bytes);

            Slot? Make(SlotKind kind, string? gamePath)
            {
                if (gamePath == null || !seen.Add(gamePath)) return null;
                if (gamePath.StartsWith("chara/common/", StringComparison.OrdinalIgnoreCase))
                {
                    // Shared by every character using it; redirecting it would paint them all.
                    Note($"Skipping shared texture {gamePath} ({kind}).");
                    return null;
                }
                readPaths.Add(ModPathIndex.Normalize(gamePath));
                var up = upstream!.Resolve(gamePath);
                var stamp = up != null && File.Exists(up)
                    ? $"{up}|{new FileInfo(up).Length}|{File.GetLastWriteTimeUtc(up).Ticks}"
                    : "game";
                var key = $"v{CompositeVersion}|{partsKey}|{kind}|{gamePath}|{stamp}";
                signature.Append('|').Append(key);
                var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
                return new Slot(kind, gamePath, up, stamp, Path.Combine(outDir!, hash + ".tex"));
            }

            var plan = new MaterialPlan(
                Make(SlotKind.Diffuse, paths.Diffuse),
                Make(SlotKind.Normal, paths.Normal),
                Make(SlotKind.Mask, paths.Mask),
                groupParts, face);
            if (plan.Slots.Any()) plans.Add(plan);
        }

        return new Plan(collection, parts, sources, looks,
                        plugins.ToDictionary(kv => kv.Key, kv => kv.Value), plans, signature.ToString(), readPaths);
    }

    // ── Compositing (background) ─────────────────────────────────────────────

    private Dictionary<string, string> Execute(Plan plan, CancellationToken ct)
    {
        // One composite at a time: a cancelled run may still be finishing when the next starts, and they share the cache.
        lock (cache.Lock)
        {
            while (staleArt.TryDequeue(out var stale))
                cache.Forget(stale);
            while (staleStamps.TryDequeue(out var stamp))
                cache.ForgetStamp(stamp);

            var redirects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var material in plan.Materials)
            {
                ct.ThrowIfCancellationRequested();
                if (!material.Slots.All(s => File.Exists(s.OutFile)))
                    CompositeMaterial(material, plan, ct);
                foreach (var slot in material.Slots)
                    if (File.Exists(slot.OutFile))
                        redirects[slot.GamePath] = slot.OutFile;
            }
            return redirects;
        }
    }

    private void CompositeMaterial(MaterialPlan material, Plan plan, CancellationToken ct)
    {
        var (sources, looks, plugins) = (plan.Sources, plan.Looks, plan.PluginSources);
        var started = DateTime.UtcNow;
        var parts = material.Parts;

        // A face: its model maps the facial art (face-paint layout) onto its texture.
        FaceMapping? face = null;
        if (material.Face is { } fp)
        {
            var model = cache.Face(fp.ModelPath, fp.Stamp, () =>
            {
                var bytes = TexIo.LoadRawFile(data, fp.ModelDisk, fp.ModelPath);
                if (bytes == null) return null;
                var read = FaceModel.Read(bytes, out var error);
                if (read == null) Plugin.Log.Warning($"Can't map facial layers onto {fp.ModelDisk ?? fp.ModelPath}: {error}.");
                else Plugin.Log.Information($"Face model {fp.ModelDisk ?? fp.ModelPath}: {read.MeshCount} skin mesh(es), {read.VertexCount} vertices, {read.TriangleCount} triangles.");
                return read;
            });
            if (model == null) return;
            face = new FaceMapping(model, fp.Stamp);
        }

        (RgbaImage Image, byte[][]? Encoded)? Base(Slot? slot)
        {
            if (slot == null) return null;
            ct.ThrowIfCancellationRequested();
            var hit = cache.Base(slot.GamePath, slot.Stamp, () =>
            {
                var img = TexIo.LoadTex(data, slot.Upstream, slot.GamePath);
                // Faces are composited (and published) at a size the facial art holds up at.
                if (img != null && face != null && img.Width < MinFaceWidth)
                    img = Resample.To(img, MinFaceWidth, img.Height * MinFaceWidth / img.Width);
                return img;
            });
            if (hit == null) Plugin.Log.Warning($"Could not decode base {slot.Upstream ?? slot.GamePath}; skipping its {slot.Kind}.");
            return hit;
        }
        static RgbaImage Copy(RgbaImage img) => new((byte[])img.Rgba.Clone(), img.Width, img.Height);

        // A part's art for one channel, bottom first: its own layer (if layered) with the wearer's look, then each plugin
        // overlay untinted at its own opacity (colour, relief and gloss alike).
        IEnumerable<OverlayCrop> Layers(BodyPart part, string file, int w, int h, Func<OverlayCrop, OverlayCrop> ownLook)
        {
            if (sources.TryGetValue(part, out var own) && cache.Overlay(part, own, file, w, h, face) is { } art)
                yield return ownLook(art);
            if (!plugins.TryGetValue(part, out var extra)) yield break;
            foreach (var (source, opacity) in extra)
                if (cache.Overlay(part, source, file, w, h, face) is { } pa)
                    yield return Faded(pa, opacity - 100);
        }

        var diffuseBase = Base(material.Diffuse);
        var normalBase = Base(material.Normal);
        var maskBase = Base(material.Mask);

        // Diffuse: the parts painted over a copy of the cached skin, inside their own rectangles only.
        RgbaImage? diffuse = null;
        var diffuseRegions = new List<OverlayCrop>();
        if (diffuseBase is { } db)
        {
            diffuse = Copy(db.Image);
            foreach (var part in parts)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var ov in Layers(part, OverlaySources.DiffuseFile, diffuse.Width, diffuse.Height,
                                          art => Tinted(art, looks[part])))
                {
                    OverlayBlend.AlphaCompositeRegion(diffuse.Rgba, diffuse.Width, ov.Rgba, ov.X, ov.Y, ov.W, ov.H);
                    diffuseRegions.Add(ov);
                }
            }
        }

        // Normal: added relief, then skin-tone suppression under the combined coverage.
        RgbaImage? normal = null;
        var normalRegions = new List<OverlayCrop>();
        if (normalBase is { } nb)
        {
            normal = Copy(nb.Image);
            var coverage = new byte[normal.Width * normal.Height];
            foreach (var part in parts)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var ov in Layers(part, OverlaySources.NormalFile, normal.Width, normal.Height,
                                          art => Faded(art, looks[part].EffectiveOpacity)))
                {
                    OverlayBlend.CompoundNormalRegion(normal.Rgba, normal.Width, ov.Rgba, ov.X, ov.Y, ov.W, ov.H);
                    OverlayBlend.AccumulateCoverageRegion(coverage, normal.Width, ov.Rgba, ov.X, ov.Y, ov.W, ov.H);
                    normalRegions.Add(ov);
                }
            }
            if (diffuse != null && normalRegions.Count > 0)
            {
                // One suppression over the union, so one strength per material: the look is global, so every part on
                // the material shares it.
                var suppression = 1f - looks[parts[0]].SkinTone / 100f;
                if (diffuse.Width == normal.Width && diffuse.Height == normal.Height)
                {
                    // Once over the union, so overlapping parts are not suppressed twice.
                    var u = Union(normalRegions);
                    OverlayBlend.SuppressSkinColorInfluenceRegion(normal.Rgba, coverage, diffuse.Rgba, normal.Width,
                                                                  u.X, u.Y, u.W, u.H, suppression);
                }
                else
                {
                    var lum = Resample.To(diffuse, normal.Width, normal.Height);
                    OverlayBlend.SuppressSkinColorInfluence(normal.Rgba, coverage, lum.Rgba, normal.Width, normal.Height, suppression);
                }
            }
        }

        // Mask: gloss where the diffuse art covers.
        RgbaImage? mask = null;
        var maskRegions = new List<OverlayCrop>();
        if (maskBase is { } mb)
        {
            mask = Copy(mb.Image);
            foreach (var part in parts)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var ov in Layers(part, OverlaySources.DiffuseFile, mask.Width, mask.Height,
                                          art => GlossWeight(art, looks[part])))
                {
                    OverlayBlend.GlossRegion(mask.Rgba, mask.Width, ov.Rgba, ov.X, ov.Y, ov.W, ov.H, GlossSpecular, GlossRoughness);
                    maskRegions.Add(ov);
                }
            }
        }

        void Write(Slot? slot, RgbaImage? img, byte[][]? baseEncoded, List<OverlayCrop> regions)
        {
            if (slot == null || img == null) return;
            ct.ThrowIfCancellationRequested();
            if (baseEncoded != null)
                TexIo.WriteBc3(img.Width, img.Height, CompositeCache.EncodeChanged(img, baseEncoded, regions), slot.OutFile);
            else
                TexIo.WriteTex(img, slot.OutFile);
        }
        Write(material.Diffuse, diffuse, diffuseBase?.Encoded, diffuseRegions);
        Write(material.Normal, normal, normalBase?.Encoded, normalRegions);
        Write(material.Mask, mask, maskBase?.Encoded, maskRegions);

        var seconds = (DateTime.UtcNow - started).TotalSeconds;
        Plugin.Framework.RunOnFrameworkThread(() => Note($"Built textures for {string.Join(", ", parts.Select(p => p.DisplayName()))} in {seconds:0.0}s."));
    }

    // ── Layer look (design: add-layer-look-settings D4) ──────────────────────
    // Cached crops are shared across composites, so a look works on a copy; the default look uses the crop as is.

    /// Diffuse art with the look's tint multiplied in and its opacity applied to the alpha (Proteus' row 16).
    private static OverlayCrop Tinted(OverlayCrop ov, LayerLook look)
    {
        var opacity = look.EffectiveOpacity;
        if (look.IsWhite && opacity == 0) return ov;
        var (tr, tg, tb) = look.TintRgb();
        var src = ov.Rgba;
        var dst = new byte[src.Length];
        OverlayBlend.ParallelPixels(0, src.Length, 4, (from, to) =>
        {
            for (int i = from; i < to; i += 4)
            {
                dst[i] = (byte)(src[i] * tr / 255);
                dst[i + 1] = (byte)(src[i + 1] * tg / 255);
                dst[i + 2] = (byte)(src[i + 2] * tb / 255);
                dst[i + 3] = OverlayBlend.ScaleAlpha(src[i + 3], opacity);
            }
        });
        return ov with { Rgba = dst };
    }

    /// Art whose alpha follows the look's opacity (normal relief and coverage fade with the layer).
    private static OverlayCrop Faded(OverlayCrop ov, int opacity)
    {
        if (opacity == 0) return ov;
        var dst = (byte[])ov.Rgba.Clone();
        OverlayBlend.ParallelPixels(3, dst.Length, 4, (from, to) =>
        {
            for (int i = from; i < to; i += 4) dst[i] = OverlayBlend.ScaleAlpha(dst[i], opacity);
        });
        return ov with { Rgba = dst };
    }

    /// The gloss weight (alpha) as Proteus mixes a mask overlay: min(art alpha × shine, opacity-adjusted coverage).
    private static OverlayCrop GlossWeight(OverlayCrop ov, LayerLook look)
    {
        var (shine, opacity) = (look.Shine, look.EffectiveOpacity);
        if (shine == 100 && opacity == 0) return ov;
        var dst = (byte[])ov.Rgba.Clone();
        OverlayBlend.ParallelPixels(3, dst.Length, 4, (from, to) =>
        {
            for (int i = from; i < to; i += 4)
            {
                var a = dst[i];
                dst[i] = Math.Min((byte)(a * shine / 100), OverlayBlend.ScaleAlpha(a, opacity));
            }
        });
        return ov with { Rgba = dst };
    }

    private static (int X, int Y, int W, int H) Union(List<OverlayCrop> regions)
    {
        int x0 = regions.Min(r => r.X), y0 = regions.Min(r => r.Y);
        int x1 = regions.Max(r => r.X + r.W), y1 = regions.Max(r => r.Y + r.H);
        return (x0, y0, x1 - x0, y1 - y0);
    }

    // ── Publishing (framework thread) ────────────────────────────────────────

    /// The managed mod folder exists and is registered with Penumbra, and our texture folder is known.
    private bool EnsureManagedMod()
    {
        if (!managedMod.Ensure()) return false;
        if (modDir == null)
        {
            modDir = managedMod.Dir!;
            outDir = Path.Combine(modDir, "textures");
            upstream = new UpstreamResolver(penumbra, modDir,
                Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "upstream.json"));
        }
        return true;
    }

    private void Publish(Plan plan, Dictionary<string, string> redirects, CancellationTokenSource cts)
    {
        if (cts.IsCancellationRequested || !ReferenceEquals(running, cts)) return;
        if (redirects.Count == 0)
        {
            Status = "Nothing to publish";
            Note("Composite produced no textures.");
            return;
        }

        var files = redirects.ToDictionary(kv => kv.Key, kv => Path.GetRelativePath(modDir!, kv.Value),
                                           StringComparer.OrdinalIgnoreCase);
        // A path whose file changed proves the reload landed once it resolves to the new file.
        var changedPath = files.Keys.FirstOrDefault(k => !publishedFiles.TryGetValue(k, out var was)
                                                         || !string.Equals(was, files[k], StringComparison.OrdinalIgnoreCase));
        // Faces aren't gear: a change touching a face texture (added, changed or removed) needs a redraw.
        var facePaths = plan.Materials.Where(m => m.Face != null).SelectMany(m => m.Slots).Select(s => s.GamePath)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changedKeys = files.Keys.Where(k => !publishedFiles.TryGetValue(k, out var was)
                                                || !string.Equals(was, files[k], StringComparison.OrdinalIgnoreCase))
                               .Concat(publishedFiles.Keys.Where(k => !files.ContainsKey(k)));
        var inPlace = !changedKeys.Any(k => facePaths.Contains(k) || publishedFacePaths.Contains(k));
        var reload = managedMod.SetRedirects(files);
        if (reload is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
        {
            // Couldn't write it, or Penumbra dropped it (e.g. after rediscovering mods): register again and retry.
            Status = "Couldn't update the Cummy mod";
            Note($"Updating the Cummy mod failed ({reload}); registering it again.");
            managedMod.ForgetRegistration();
            Schedule();
            return;
        }
        if (!managedMod.Enable(plan.Collection))
            Note("Couldn't enable the Cummy mod in your collection - enable it in Penumbra.");

        publishedCollection = plan.Collection;
        publishedFiles = files;
        publishedFacePaths = facePaths;
        var changed = plan.Signature != lastSignature;
        lastSignature = plan.Signature;
        lastReadPaths = plan.ReadPaths;
        Plugin.Log.Debug($"Composite reads {lastReadPaths.Count} game path(s): {string.Join(", ", lastReadPaths)}.");
        RefreshSettingsSnapshot(plan.Collection);
        Status = $"Showing {plan.Parts.Count} layered part(s)";
        Note($"Published {files.Count} texture(s) for {string.Join(", ", plan.Parts.Select(p => p.DisplayName()))}.");
        Prune();

        // Re-publishing identical content (after a probe) needs no redraw: those textures are already on screen.
        if (!changed) return;
        if (changedPath != null) RedrawWhenLive(changedPath, redirects[changedPath], inPlace);
        else penumbra.RedrawPlayer();   // only removals: no path to prove the reload by
    }

    /// Empties the managed mod. True when it carried redirects.
    private bool Unpublish()
    {
        if (publishedCollection == null || modDir == null) return false;
        if (managedMod.SetRedirects(new Dictionary<string, string>()) == PenumbraApiEc.UnknownError) return false;
        lastUnpublishedPath = publishedFiles.Keys.FirstOrDefault();
        lastUnpublishedHadFace = publishedFacePaths.Count > 0;
        publishedFacePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        publishedCollection = null;
        publishedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return true;
    }

    /// Show the change once Penumbra resolves <paramref name="gamePath"/> to <paramref name="expectedFile"/>, or - when
    /// <paramref name="expectedFile"/> is null (we just emptied the mod) - to anything but our own files: in place when
    /// <paramref name="inPlace"/>, else with a redraw.
    private void RedrawWhenLive(string? gamePath, string? expectedFile, bool inPlace)
    {
        if (gamePath == null)
        {
            penumbra.RedrawPlayer();
            return;
        }
        pendingLive = new PendingLive(gamePath, expectedFile, DateTime.UtcNow + LiveTimeout, inPlace);
    }

    /// Refreshes the body in place through Glamourer when <paramref name="inPlace"/> and Glamourer takes it, then
    /// checks that it showed (<see cref="PollVerify"/>); otherwise redraws.
    private void ShowChange(string gamePath, string? expectedFile, bool inPlace)
    {
        if (inPlace && glamourer.ReapplyEquipment())
        {
            Plugin.Log.Debug($"Refreshing in place ({Path.GetFileName(gamePath)}).");
            pendingVerify = new PendingVerify(gamePath, expectedFile, DateTime.UtcNow + VerifyTimeout);
            nextVerifyCheck = DateTime.UtcNow + VerifyPoll;
            return;
        }
        Plugin.Log.Debug($"Redrawing ({(inPlace ? "Glamourer can't refresh in place" : "face changed")}).");
        penumbra.RedrawPlayer();
    }

    /// Whether the character now has the expected file loaded for the refreshed path; redraws once the refresh has had
    /// its time. A path nothing has loaded counts as shown: whatever loads it next gets the new file.
    private void PollVerify()
    {
        if (DateTime.UtcNow < nextVerifyCheck) return;
        nextVerifyCheck = DateTime.UtcNow + VerifyPoll;
        var pending = pendingVerify!;
        var loaded = penumbra.GetPlayerLoadedFiles(pending.GamePath);
        var shown = loaded != null && (pending.ExpectedFile != null
            ? loaded.Count == 0 || loaded.Any(f => SamePath(f, pending.ExpectedFile) || upstream?.IsStackedOutput(f) == true)
            : loaded.All(f => upstream == null || !upstream.IsOwnOutput(f)));
        if (shown)
        {
            pendingVerify = null;
            Plugin.Log.Debug($"In-place refresh showed {Path.GetFileName(pending.GamePath)}.");
            return;
        }
        if (DateTime.UtcNow < pending.Deadline) return;
        pendingVerify = null;
        Note($"In-place refresh did not take for {Path.GetFileName(pending.GamePath)} - redrawing.");
        penumbra.RedrawPlayer();
    }

    private void PollLive()
    {
        var pending = pendingLive!;
        var resolved = penumbra.ResolvePlayer(pending.GamePath);
        var live = pending.ExpectedFile != null
            ? resolved != null && SamePath(resolved, pending.ExpectedFile)
            : upstream == null || !upstream.IsOwnOutput(resolved);
        // A compositor stacked above us (Proteus) keeps answering with its own file, built on ours: that is live.
        if (!live && upstream != null && upstream.IsStackedOutput(resolved)) live = true;
        if (!live && DateTime.UtcNow < pending.Deadline) return;

        pendingLive = null;
        if (!live)
        {
            Note($"Penumbra still resolves {Path.GetFileName(pending.GamePath)} to {resolved ?? "game data"} after "
               + $"{LiveTimeout.TotalSeconds:0}s - redrawing anyway. Another mod may outrank Cummy for this texture.");
            Plugin.Log.Warning($"Cummy mod not live for {pending.GamePath}: resolves to {resolved ?? "game data"}.");
        }
        // Not live: an in-place refresh would load the old file again, so redraw as before.
        ShowChange(pending.GamePath, pending.ExpectedFile, pending.InPlace && live);
    }

    private static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    /// Deletes textures the manifest no longer names.
    private void Prune()
    {
        try
        {
            if (outDir == null || !Directory.Exists(outDir)) return;
            var keep = new HashSet<string>(
                publishedFiles.Values.Select(rel => Path.GetFullPath(Path.Combine(modDir!, rel))),
                StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(outDir, "*.tex"))
            {
                if (keep.Contains(Path.GetFullPath(file))) continue;
                try { File.Delete(file); } catch { /* in use; next prune */ }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Failed to prune old outputs.");
        }
    }
}
