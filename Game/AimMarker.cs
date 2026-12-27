using System.Reflection;
using Keen.Game2.Client.GameSystems.PlayerControl.PlayerInput.InputHandlers;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.Game2.Simulation.WorldObjects.Shared.Movement;
using Keen.VRage.Physics.Data;
using SE2Core;

namespace SE2ConnectedMassFix.Game;

/// <summary>
/// The game shows the aiming marker, and lets the third-person camera follow it, only when the seat's own
/// grid has gyros. This also allows it when the ship is turned by gyros on its other grids. Client side,
/// display only: steering works without it.
/// </summary>
internal static class AimMarker
{
    private static FieldInfo _block = null!, _cockpit = null!, _definition = null!;
    private static PropertyInfo _enabled = null!, _aimInput = null!;
    private static MethodInfo _recheck = null!;
    private static volatile CockpitInputHandlerComponent? _handler;
    private static volatile bool _shownWith;

    public static void Declare(Feature f)
    {
        var handler = typeof(CockpitInputHandlerComponent);
        _block = f.NeedField(handler, "_observedBlock")!;
        _cockpit = f.NeedField(handler, "_observedCockpit")!;
        _definition = f.NeedField(handler, "_definition")!;
        _recheck = (MethodInfo)f.NeedMethod(handler, "OnMotionChanged")!;
        f.Need("cockpit enabled state", () => (_enabled = _cockpit.FieldType.GetProperty("IsEnabled")!) != null);
        f.Need("cockpit aim input", () => (_aimInput = _definition.FieldType.GetProperty("YawPitchAnalog")!) != null);
        f.Postfix(handler, "CheckVisibility", typeof(AimMarker), nameof(CheckVisibilityPostfix));
        f.Prefix(handler, "UpdateVisibility", typeof(AimMarker), nameof(UpdateVisibilityPrefix));
        // Only to compile the callers again, in case the shipped code has the methods above built in.
        f.Postfix(handler, "ComputeReticlePositioning", typeof(AimMarker), nameof(Recompile));
        f.Postfix(handler, "UpdateVisibility_InvocationStub", typeof(AimMarker), nameof(Recompile));
    }

    private static void Recompile() { }

    /// <summary>Not if an error switched the flying fix off: those gyros aren't used then.</summary>
    private static bool Wanted => FlownShips.OtherGyrosInUse && Hooks.Fix.On;

    private static void UpdateVisibilityPrefix(CockpitInputHandlerComponent __instance)
    {
        _handler = __instance;
        _shownWith = Wanted;
    }

    private static void CheckVisibilityPostfix(CockpitInputHandlerComponent __instance, ref bool __result)
    {
        if (__result || !Wanted || _aimInput.GetValue(_definition.GetValue(__instance)) == null
            || _enabled.GetValue(_cockpit.GetValue(__instance)) is not true
            || _block.GetValue(__instance) is not CubeBlockComponent { Grid: { } grid })
            return;
        __result = grid.Data.TryGet<MaxTorqueData>(out var torque) && torque.MaxTorque == 0f
            && grid.Entity.TryGet<GridPhysicsComponent>() is { } physics && physics.GridMotionType != BodyArgs.Motion.Static;
    }

    /// <summary>Engine thread, 1 Hz. The game rechecks the marker only when the seat's own grid changes, and
    /// right after sitting down the ship's other gyros aren't known yet.</summary>
    public static void Tick()
    {
        if (_handler is not { } handler || _shownWith == Wanted)
            return;
        _shownWith = Wanted;
        if (handler.Entity?.Scene is { } scene && Sessions.Client is { } client && ReferenceEquals(client.Scene, scene)
            && scene.IsEntityAlive(handler.Entity.DEntity))
            _recheck.Invoke(handler, new object?[] { null, BodyArgs.Motion.Dynamic });
        else
            _handler = null;
    }
}
