using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace Cummy.Compositor;

/// Whether the local player is in a looping animation that a redraw would restart: an emote loop (dancing, and the
/// like) or a position loop (sitting, ground sitting, dozing). Changes caused only by timers wait while this is true.
/// Framework thread.
public static unsafe class EmoteGate
{
    public static bool IsBusy()
    {
        if (Plugin.ObjectTable.LocalPlayer is not { } me || me.Address == 0) return false;
        var chara = (Character*)me.Address;
        return chara->Mode is CharacterModes.EmoteLoop or CharacterModes.InPositionLoop;
    }
}
