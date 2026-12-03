using System;
using System.Linq;
using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Cummy.Compositor;
using Cummy.Ipc;
using Cummy.Messaging;
using Cummy.Pairing;
using Cummy.State;
using Cummy.Windows;

namespace Cummy;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private const string CommandName = "/cummy";

    public Configuration Configuration { get; init; }

    public readonly WindowSystem WindowSystem = new("Cummy");

    private readonly LayerState layers;
    private readonly ChatSender sender;
    private readonly ChatListener listener;
    private readonly PairingService pairing;
    private readonly CreampieService creampies;
    private readonly SimpleHeelsIpc heels;
    private readonly PresencePublisher presence;
    private readonly SyncOutbox outbox;
    private readonly GlamourerIpc glamourer;
    private readonly DripVfx dripVfx;
    private readonly DripRings dripRings;
    private readonly PenumbraIpc penumbra;
    private readonly Cummy.Proteus.ProteusIpc proteus;
    private readonly OverlaySources overlaySources;
    private readonly CompositorService compositor;
    private readonly MainWindow mainWindow;
    private readonly SettingsWindow settingsWindow;
    private readonly LayerPickerWindow pickerWindow;
    private readonly InviteWindow inviteWindow;
    private readonly QuickLayerWindow quickLayerWindow;
    private readonly WashOffService washOff;
    private readonly DripService drip;
    private readonly TimedChangesService timedChanges;
    private readonly MoodlesIpc moodles;
    private readonly MoodleService moodleService;
    private readonly PluginRelay relay;
    private readonly PluginOverlays pluginOverlays;
    private readonly ManagedMod managedMod;
    private readonly CummyApi api;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        if (Configuration.Migrate()) Configuration.Save();

        layers = new LayerState(Configuration);
        drip = new DripService(Configuration, layers);
        timedChanges = new TimedChangesService(Configuration, layers, drip);
        sender = new ChatSender();
        listener = new ChatListener();
        creampies = new CreampieService(Configuration, layers);
        heels = new SimpleHeelsIpc(PluginInterface);
        Proximity.Heels = heels;
        outbox = new SyncOutbox(Configuration, layers, heels);
        pairing = new PairingService(Configuration, layers, sender, listener, creampies, outbox);
        presence = new PresencePublisher(layers, pairing, heels);
#if DEBUG
        TagLatencyProbe.Instance = new TagLatencyProbe(heels);
#endif
        penumbra = new PenumbraIpc(PluginInterface);
        overlaySources = new OverlaySources(Configuration);
        proteus = new Cummy.Proteus.ProteusIpc(PluginInterface);
        pluginOverlays = new PluginOverlays(Configuration, PluginInterface);
        managedMod = new ManagedMod(penumbra);
        glamourer = new GlamourerIpc(PluginInterface);
        dripRings = new DripRings(Configuration, layers, creampies, glamourer);
        dripVfx = new DripVfx(managedMod, dripRings, penumbra);   // rebuilds the effects before the rings move
        compositor = new CompositorService(penumbra, layers, DataManager, overlaySources, Configuration, proteus, pluginOverlays,
                                           managedMod, glamourer);
        moodles = new MoodlesIpc(PluginInterface);
        moodleService = new MoodleService(Configuration, layers, pairing, moodles);
        relay = new PluginRelay(Configuration, layers, sender, listener);
        api = new CummyApi(Configuration, pairing, layers, relay, pluginOverlays, creampies);

        settingsWindow = new SettingsWindow(Configuration, layers, pairing, overlaySources, compositor, moodles, moodleService, drip, api, relay, pluginOverlays, creampies,
                                          dripRings, outbox);
        pickerWindow = new LayerPickerWindow(pairing);
        mainWindow = new MainWindow(Configuration, layers, pairing, compositor, timedChanges, pickerWindow, ToggleConfigUi, creampies);
        inviteWindow = new InviteWindow(pairing);
        WindowSystem.AddWindow(mainWindow);
        WindowSystem.AddWindow(settingsWindow);
        WindowSystem.AddWindow(pickerWindow);
        WindowSystem.AddWindow(inviteWindow);
        quickLayerWindow = new QuickLayerWindow(Configuration, pairing, layers);
        WindowSystem.AddWindow(quickLayerWindow);
        washOff = new WashOffService(Configuration, layers, creampies);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open Cummy. /cummy settings opens settings; /cummy clean cleans everything; /cummy clean <part> cleans one part (e.g. chest, arm left). Cleaning by hand is off while drying off or washing off is on."
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        CommandManager.RemoveHandler(CommandName);

        api.Dispose();
        relay.Dispose();
        washOff.Dispose();
        timedChanges.Dispose();
        drip.Dispose();
        moodleService.Dispose();
        moodles.Dispose();
        WindowSystem.RemoveAllWindows();

        dripRings.Dispose();
        dripVfx.Dispose();
        glamourer.Dispose();
        compositor.Dispose();
        pluginOverlays.Dispose();
        proteus.Dispose();
        penumbra.Dispose();
        pairing.Dispose();
        listener.Dispose();
        outbox.Dispose();
        sender.Dispose();
        presence.Dispose();
#if DEBUG
        TagLatencyProbe.Instance?.Dispose();
        TagLatencyProbe.Instance = null;
#endif
        heels.Dispose();
        creampies.Dispose();
        layers.Dispose();
    }

    private void OnCommand(string command, string args)
    {
        var words = args.Trim();
        if (words.Length == 0)
        {
            ToggleMainUi();
            return;
        }

        var verb = words.Split(' ', 2)[0];
        if (verb.Equals("settings", StringComparison.OrdinalIgnoreCase) || verb.Equals("config", StringComparison.OrdinalIgnoreCase))
        {
            ToggleConfigUi();
            return;
        }
        if (!verb.Equals("clean", StringComparison.OrdinalIgnoreCase))
        {
            Notifier.Error($"Unknown command '{verb}'. Try /cummy, /cummy settings or /cummy clean [part].");
            return;
        }

        var target = words.Length > verb.Length ? words[verb.Length..].Trim() : "";
        var all = target.Length == 0 || target.Equals("all", StringComparison.OrdinalIgnoreCase)
                  || target.Equals("everything", StringComparison.OrdinalIgnoreCase);
        var part = default(BodyPart);
        if (!all && !BodyParts.TryParseName(target, out part))
        {
            var names = string.Join(", ", BodyParts.DisplayOrder.Select(p => p.DisplayName().ToLowerInvariant()));
            Notifier.Error($"Unknown part '{target}'. Parts: {names}.");
            return;
        }

#if !DEBUG
        // Dev builds keep the command so testing doesn't mean waiting for timers or water.
        if (Configuration.HowYouGetClean() is { } how)
        {
            Notifier.Info($"You can't clean yourself while drying off or washing off is on. {how} (Or a partner can lick it off.)");
            return;
        }
#endif

        if (all)
        {
            var cleaned = layers.CleanAll(LayerChange.Of(ChangeCause.Clean));
            cleaned |= creampies.EndAll(CreampieCause.Clean) > 0;
            Notifier.Info(cleaned ? "All wiped clean... for now." : "You're already clean.");
            return;
        }
        var partName = part.DisplayName().ToLowerInvariant();
        Notifier.Info(layers.Clean(part, LayerChange.Of(ChangeCause.Clean)) ? $"Wiped the cum off your {partName}." : $"Your {partName} is already clean.");
    }

    public void ToggleConfigUi() => settingsWindow.Toggle();

    public void ToggleMainUi() => mainWindow.Toggle();
}
