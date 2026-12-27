using System.Reflection;
using Keen.Game2.Simulation;
using Keen.Game2.Client.UI.HUD.Movement;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.CoreData;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Physics;
using Keen.VRage.Physics.Data;
using SE2Core;

namespace SE2ConnectedMassFix.Game;

/// <summary>
/// The speedometer shows the speed the game reports for the flown grid. For a docked ship that's the speed of its
/// origin, which swings around while the ship turns on the spot. This shows the speed of the common centre of
/// everything joined instead. Client side, display only.
/// </summary>
internal static class Speedometer
{
    private const int MaxGrids = 256;

    private static MethodInfo _target = null!;
    private static FieldInfo _config = null!;
    private static PropertyInfo _safeSpeed = null!, _safeTolerance = null!;

    public static void Declare(Feature f)
    {
        var hud = typeof(MovementHUDScreenViewModel);
        _target = (MethodInfo)f.NeedMethod(hud, "get_TargetEntity")!;
        _config = f.NeedField(hud, "_configuration")!;
        f.Need("safe speed setting", () => (_safeSpeed = _config.FieldType.GetProperty("SafeSpeed")!) != null);
        f.Need("safe speed tolerance", () => (_safeTolerance = _config.FieldType.GetProperty("SafeSpeedTolerance")!) != null);
        f.Postfix(hud, "Update", typeof(Speedometer), nameof(UpdatePostfix));
    }

    private static void UpdatePostfix(MovementHUDScreenViewModel __instance)
    {
        if (GameFeatureConfig.MultiplayerEnabled)
            return;
        if (_target.Invoke(__instance, null) is not Entity { Scene: not null } entity || entity.TryGet<CubeGridComponent>() == null
            || entity.GetSession<IPhysics>() is not { } physics || CommonSpeed(physics, entity) is not { } speed)
            return;
        __instance.Speed = speed;
        object config = _config.GetValue(__instance)!;
        __instance.ShowSafeSpeedIndicator = speed <= (float)_safeSpeed.GetValue(config)! * (float)_safeTolerance.GetValue(config)!;
    }

    /// <summary>Null when the game's own figure is right: nothing joined, or a station holds the ship.</summary>
    private static float? CommonSpeed(IPhysics physics, Entity root)
    {
        if (!physics.HasBody(root.DEntity))
            return null;
        Scene scene = root.Scene!;
        using var joined = Keen.VRage.Library.Memory.Buffer.Inline8<DEntity>("ConnectedMassFix");
        physics.GetDirectlyConnectedBodies(root.DEntity, joined);
        if (joined.Count == 0)
            return null;

        var visited = new HashSet<DEntity> { root.DEntity };
        var pending = new Stack<DEntity>();
        pending.Push(root.DEntity);
        Vector3 momentum = Vector3.Zero;
        float mass = 0f;
        while (pending.TryPop(out var current))
        {
            if (!scene.IsEntityAlive(current) || !physics.HasBody(current))
                continue;
            var data = new DEntityContext(scene, current);
            if (!data.Has<DynamicTag>() || visited.Count > MaxGrids
                || !data.TryGet<RigidBodyMassProperties>(out var own) || !(own.InvMass > 0f)
                || !data.TryGet<RigidBodyData>(out var body))
                return null;
            momentum += Assemblies.CentreSpeed(data, body, own, Assemblies.IsMerged(physics, current)) * own.Mass;
            mass += own.Mass;
            joined.Clear();
            physics.GetDirectlyConnectedBodies(current, joined);
            foreach (var other in joined.Data)
                if (visited.Add(other))
                    pending.Push(other);
        }
        float speed = mass > 0f ? (momentum / mass).Length() : float.NaN;
        return !float.IsFinite(speed) ? null : speed < 0.005f ? 0f : speed;
    }
}
