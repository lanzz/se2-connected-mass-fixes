using System.Reflection;
using System.Runtime.CompilerServices;
using Keen.Game2.Client.UI.HUD.Toolbar.ToolbarTiles;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Views;
using Keen.Game2.Simulation.GameSystems.Toolbars;
using Keen.Game2.Simulation.GameSystems.Toolbars.Actions;
using Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Tools;
using Keen.VRage.Multiplayer.NetworkStories;
using Keen.VRage.Multiplayer.SecureIds;
using Keen.VRage.Multiplayer.Utils;
using SE2Core;

namespace SE2ConnectedMassFix.Game;

/// <summary>
/// "Control" for one rotor, hinge or piston. When you put a single block on a seat's toolbar with "control",
/// the game saves only its type, so the slot moves every such block on the ship. This saves the block itself,
/// with the game's own request for that (the one every other action uses). Groups already work.
///
/// Drills, welders, grinders and weapons stay by type: one slot for all of them is what you want there.
/// All on the UI thread.
/// </summary>
internal static class SingleBlockControl
{
    private static FieldInfo _dialog = null!;

    /// <summary>The block whose action is being picked.</summary>
    private static EntityId? _block;

    public static void Declare(Feature f)
    {
        var toolbar = typeof(ControlPanelToolbarViewModel);
        Type[] block = [typeof(ControlPanelEntityViewModel), typeof(ToolbarTileViewModel)], slot = [typeof(ToolbarTileViewModel)];
        _dialog = f.NeedField(toolbar, "_editActionScreen")!;
        f.Prefix(toolbar, "EditTile", typeof(SingleBlockControl), nameof(EditPrefix), block);
        f.Prefix(typeof(StreamedControlPanelSessionComponent), "RequestSetTileKind", typeof(SingleBlockControl), nameof(SetKindPrefix));
        f.Postfix(typeof(StreamedControlPanelSessionComponent), "RequestSetTileKind", typeof(SingleBlockControl), nameof(SetKindPostfix));
        // Only to compile the callers again, in case the shipped code has the methods above built in.
        f.Postfix(typeof(BlockControlsScreen), "OnDrop", typeof(SingleBlockControl), nameof(Recompile));
        foreach (var args in new[] { block, slot })
            if (f.NeedMethod(toolbar, "EditTile", args)?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType is { } body)
                f.Postfix(body, "MoveNext", typeof(SingleBlockControl), nameof(Recompile));
    }

    private static void Recompile() { }

    /// <summary>
    /// The game opens the dialog for picking an action, unless one is open already. Runs for a block dragged onto
    /// a slot and for a click on a single-block slot. Clicking a slot for a whole type does nothing in the game.
    /// </summary>
    private static void EditPrefix(ControlPanelToolbarViewModel __instance, ControlPanelEntityViewModel block)
        => Hooks.Control.Run(() =>
        {
            if (_dialog.GetValue(__instance) == null)
                _block = block.Model.EntityId;
        });

    /// <summary>
    /// Sends the request for the block, and points the one for the type at a slot that doesn't exist, which the
    /// game ignores. Letting it through first would also clear another slot that controls the whole type.
    /// </summary>
    private static void SetKindPrefix(StreamedControlPanelSessionComponent __instance, EntityId toolbarId, int toolbarIndex,
        ControlPanelListModel controlPanel, ref ToolbarSelection tile, Detached<IToolbarAction> action, out NetworkStory? __state)
    {
        var slot = tile;
        __state = Hooks.Control.Run(() =>
        {
            var block = _block;
            _block = null;
            return block is { } id && action.Value is (HingeBlockToolAction or PistonBlockToolAction)
                ? __instance.RequestSetTile(toolbarId, toolbarIndex, id, controlPanel, slot, action)
                : null;
        }, null);
        if (__state != null)
            tile = new ToolbarSelection(-1, -1);
    }

    private static void SetKindPostfix(ref NetworkStory __result, NetworkStory? __state) => __result = __state ?? __result;
}
