using System.Collections.Concurrent;
using System.Reflection;
using Keen.Game2.Simulation;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Physics.Constraints;
using Keen.VRage.Physics.Constraints.Data;
using Keen.VRage.Physics.Data;
using SE2Core;

namespace SE2ConnectedMassFix.Game;

/// <summary>
/// Keeps a piston closed while it's being welded. The game makes the new top part standing still, even
/// when the base is drifting, and an unfinished piston has no motor force, so the base slides away from
/// its top and the piston opens. Here the top starts with the base's motion, and the motor of an unfinished
/// piston holds its position. Rotors and hinges get the same, so they don't swing before they're built.
/// The top also starts with the base's dampener setting, and a projected rotor or hinge at its projected angle.
/// </summary>
internal static class NewTops
{
    private const int GiveUpAfter = 30;   // ticks to wait for the new top

    private static readonly List<(ToppedMechanicalBlockComponent Base, int Ticks)> Waiting = new();
    private static Session? _session;
    private static FieldInfo _constraint = null!, _hingeMotor = null!;

    public static void Declare(Feature f)
    {
        f.Prefix(typeof(Scene), "Tick", typeof(NewTops), nameof(TickPrefix));
        f.Prefix(typeof(ToppedMechanicalBlockComponent), "RequestSpawnTop", typeof(NewTops), nameof(SpawnTopPrefix));
        f.Postfix(typeof(ToppedMechanicalBlockComponent), "RequestSpawnTop", typeof(NewTops), nameof(SpawnTopPostfix));
        f.Postfix(typeof(PistonComponent), "CreateConstraint", typeof(NewTops), nameof(CreateConstraintPostfix));
        f.Prefix(typeof(HingeComponent), "CreateConstraint", typeof(NewTops), nameof(HingeConstraintPrefix));
        f.Postfix(typeof(HingeComponent), "CreateConstraint", typeof(NewTops), nameof(CreateConstraintPostfix));
        _hingeMotor = f.NeedField(typeof(HingeComponent), "_motor")!;
        _constraint = f.NeedField(typeof(MechanicalBlockComponent), "_constraint")!;
    }

    /// <summary>Single player only, and only the server's world.</summary>
    private static bool Applies(MechanicalBlockComponent block) =>
        !GameFeatureConfig.MultiplayerEnabled && Sessions.Server is { } server && ReferenceEquals(block.Entity.Scene, server.Scene);

    /// <summary>With a top already attached, the game does nothing here, and neither do we.</summary>
    private static void SpawnTopPrefix(ToppedMechanicalBlockComponent __instance, out bool __state)
    {
        __state = __instance.ConnectedEntity == null;
        if (__state && __instance is HingeComponent hinge)
            StartAngles.TryRemove(hinge, out _);   // from an earlier try that was blocked
    }

    private static void SpawnTopPostfix(ToppedMechanicalBlockComponent __instance, bool __state)
    {
        if (__state && Applies(__instance))
            Waiting.Add((__instance, 0));
    }

    private static void TickPrefix(Scene __instance)
    {
        var server = Sessions.Server;
        if (server == null || !ReferenceEquals(server.Scene, __instance))
            return;
        if (!ReferenceEquals(server, _session))
        {
            // A top made while the world loads can already be waiting; anything else is from an old world.
            Waiting.RemoveAll(w => !ReferenceEquals(w.Base.Entity.Scene, __instance));
            foreach (var hinge in StartAngles.Keys)
                if (!ReferenceEquals(hinge.Entity.Scene, __instance))
                    StartAngles.TryRemove(hinge, out _);
            _session = server;
        }
        HoldUnfinished(__instance);
        for (int i = Waiting.Count - 1; i >= 0; i--)
        {
            var (bottom, ticks) = Waiting[i];
            Waiting.RemoveAt(i);
            if (bottom.Entity.Scene == null || !__instance.IsEntityAlive(bottom.Entity.DEntity))
                continue;
            if (MatchMotion(bottom))
                continue;
            if (ticks < GiveUpAfter)
                Waiting.Add((bottom, ticks + 1));
            else if (bottom is HingeComponent hinge)
                StartAngles.TryRemove(hinge, out _);   // blocked: a top attached later has its own angle
        }
    }

    private static bool MatchMotion(ToppedMechanicalBlockComponent bottom)
    {
        var grid = bottom.Entity.TryGet<CubeBlockComponent>()?.Grid;
        var topGrid = bottom.ConnectedEntity?.TryGet<CubeBlockComponent>()?.Grid;
        if (grid == null || topGrid == null
            || !grid.Data.TryGet<RigidBodyData>(out var motion) || !topGrid.Data.TryGet<RigidBodyData>(out _)
            || !grid.Data.TryGet<RigidBodyMassProperties>(out var mass) || !topGrid.Data.TryGet<RigidBodyMassProperties>(out var topMass))
            return false;
        Vector3D centre = WorldTransform.Transform((Vector3D)mass.CenterOfMass, grid.Data.GetWorldTransform());
        Vector3D topCentre = WorldTransform.Transform((Vector3D)topMass.CenterOfMass, topGrid.Data.GetWorldTransform());
        Vector3 linear = motion.LinearVelocity + motion.AngularVelocity.Cross((Vector3)(topCentre - centre));
        if (linear.IsValid() && motion.AngularVelocity.IsValid())
        {
            ref var top = ref topGrid.Data.GetWritePtr<RigidBodyData>();
            top.LinearVelocity = linear;
            top.AngularVelocity = motion.AngularVelocity;
        }
        // A new grid always starts with dampeners on; give it the setting of the grid it's mounted on.
        if (topGrid.Data.Has<DampeningData>() != grid.Data.Has<DampeningData>())
            topGrid.Data.ToggleDampeners();
        return true;
    }

    // ------------------------------------------------------------------ starting angle

    /// <summary>Angles for joints about to be made. The client's thread also looks in here.</summary>
    private static readonly ConcurrentDictionary<HingeComponent, float> StartAngles = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// A new top was turned by <paramref name="turned"/>. That can't tell 250 degrees from -110, and with
    /// limits the wrong one would make the joint swing round, so the joint starts from the saved angle.
    /// </summary>
    public static void StartAngle(HingeComponent hinge, float saved, float turned)
    {
        if (SameAngle(saved, turned) || SameAngle(saved, -turned))
            StartAngles[hinge] = saved;
        else if (SameAngle(turned, 0f))
            StartAngles[hinge] = 0f;
        else
            StartAngles.TryRemove(hinge, out _);
    }

    private static bool SameAngle(float a, float b) => Math.Abs(MathF.IEEERemainder(a - b, MathF.Tau)) < 0.05f;

    private static void HingeConstraintPrefix(HingeComponent __instance)
    {
        if (StartAngles.TryRemove(__instance, out float angle) && __instance.Entity.Data.Has<HingeComponent.HingeData>())
            __instance.Entity.Data.GetWritePtr<HingeComponent.HingeData>().CurrentAngle = angle;
    }

    // ------------------------------------------------------------------ holding

    /// <summary>Bases that got their top while unfinished. Also filled on the client's thread and while a
    /// world loads; the server tick throws out what isn't its own.</summary>
    private static readonly ConcurrentDictionary<ToppedMechanicalBlockComponent, byte> Unfinished = new(ReferenceEqualityComparer.Instance);

    private static void CreateConstraintPostfix(ToppedMechanicalBlockComponent __instance)
    {
        if (IsUnfinished(__instance))
            Unfinished.TryAdd(__instance, 0);
    }

    /// <summary>By build progress, not "functional": a finished piston that breaks should let go as usual.</summary>
    private static bool IsUnfinished(ToppedMechanicalBlockComponent bottom) =>
        bottom.Entity.TryGet<FunctionalBlockComponent>() is { } block && block.BuildProgress < block.Definition.MinFunctionalBuildProgress;

    /// <summary>
    /// Checked every tick instead of on the game's events: those don't come after a load, nor when a piston
    /// is finished without power, and changing its settings switches the motor off again.
    /// </summary>
    private static void HoldUnfinished(Scene scene)
    {
        foreach (var bottom in Unfinished.Keys)
        {
            if (GameFeatureConfig.MultiplayerEnabled || !ReferenceEquals(bottom.Entity.Scene, scene) || !scene.IsEntityAlive(bottom.Entity.DEntity))
            {
                Unfinished.TryRemove(bottom, out _);
                continue;
            }
            bool unfinished = IsUnfinished(bottom);
            if (!unfinished)
                Unfinished.TryRemove(bottom, out _);
            if (_constraint.GetValue(bottom) is not IPhysicsConstraint constraint)
                continue;
            bool off = bottom.Entity.Data.Has<DisabledTag>();
            if (bottom is PistonComponent piston)
                Hold(piston, constraint, unfinished, off);
            else if (bottom is HingeComponent hinge)
                Hold(hinge, constraint, unfinished, off);
        }
    }

    private static void Hold(PistonComponent piston, IPhysicsConstraint constraint, bool unfinished, bool off)
    {
        if (piston.Locked || piston.Force <= 1e-5f || !constraint.TryGet<IPrismaticConstraint>(out var joint))
            return;
        if (unfinished && !joint.MotorEnabled)
        {
            joint.MotorTargetPosition = Math.Clamp(piston.CurrentPosition, piston.LocalDistanceMin, piston.LocalDistanceMax);
            joint.MotorEnabled = true;
        }
        else if (!unfinished && off)
            joint.MotorEnabled = false;   // finished but not working: loose, as in the normal game
    }

    /// <summary>With limits the motor holds an angle; without (most rotors) it's a speed motor, held at zero.</summary>
    private static void Hold(HingeComponent hinge, IPhysicsConstraint constraint, bool unfinished, bool off)
    {
        if (hinge.Locked || hinge.Force <= 1e-5f || !constraint.TryGet<IHingeConstraint>(out var joint))
            return;
        if (_hingeMotor.GetValue(hinge) is IVelocityConstraintMotor motor)
        {
            float speed = unfinished ? 0f : hinge.Velocity;
            if (motor.VelocityTarget != speed)
                motor.VelocityTarget = speed;
        }
        if (unfinished && !joint.MotorEnabled)
        {
            joint.MotorTargetAngle = joint.CurrentAngle;
            joint.MotorEnabled = true;
        }
        else if (!unfinished && off)
            joint.MotorEnabled = false;
    }
}
