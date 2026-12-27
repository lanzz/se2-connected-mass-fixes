using System.Reflection;
using Keen.Game2.Simulation;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks;
using Keen.VRage.Core;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Physics.Constraints;
using Keen.VRage.Physics.Constraints.Data;
using SE2Core;

namespace SE2ConnectedMassFix.Game;

/// <summary>
/// Hinges and limited rotors swing to 0 degrees after loading a world. Their motor holds a target angle, and the game
/// copies the joint's angle to that target: when it makes the joint, when the block starts working, and while it
/// turns. But the physics engine only adds the joint later, and until then the angle reads as 0. Pistons don't have
/// this: the game works out their target from where the two blocks are. This does the same for hinges and rotors,
/// each time the game has read a 0.
/// </summary>
internal static class HingeTargets
{
    private static FieldInfo _constraint = null!;

    public static void Declare(Feature f)
    {
        var hinge = typeof(HingeComponent);
        _constraint = f.NeedField(typeof(MechanicalBlockComponent), "_constraint")!;
        f.Postfix(hinge, "ToggleConstraintMotor", typeof(HingeTargets), nameof(TogglePostfix));
        f.Postfix(hinge, "UpdateMotorTargetPosition", typeof(HingeTargets), nameof(TurnPostfix));
        // Only to compile the callers again, in case the shipped code has the methods above built in.
        f.Postfix(hinge, "CreateConstraint", typeof(HingeTargets), nameof(Recompile));
        f.Postfix(hinge, "OnWorkingChanged", typeof(HingeTargets), nameof(Recompile));
        f.Postfix(hinge, "OnWorkingChanged_InvocationStub", typeof(HingeTargets), nameof(Recompile));
        f.Postfix(hinge, "UpdateMotorTargetPosition_InvocationStub", typeof(HingeTargets), nameof(Recompile));
    }

    private static void Recompile() { }

    private static void TogglePostfix(HingeComponent __instance, IPhysicsConstraint constraint, bool enabled)
    {
        if (enabled)
            Correct(__instance, constraint);
    }

    private static void TurnPostfix(HingeComponent __instance)
    {
        if (__instance.Velocity != 0f && _constraint.GetValue(__instance) is IPhysicsConstraint constraint)
            Correct(__instance, constraint);
    }

    /// <summary>While a world loads this comes before its session is known, so it can't tell server from client.
    /// The client only shows what the server sends, so there it makes no difference.</summary>
    private static void Correct(HingeComponent hinge, IPhysicsConstraint constraint)
    {
        if (GameFeatureConfig.MultiplayerEnabled || !constraint.TryGet<IHingeConstraint>(out var joint) || joint.CurrentAngle != 0f
            || hinge.LocalMaxLimit == float.MaxValue      // no limits: its motor holds a speed, not an angle
            || hinge.ConnectedEntity?.TryGet<MechanicalBlockComponent>() is not { } top)
            return;
        var turned = ((RelativeTransform)WorldTransform.GetRelativeTransform(top.WorldSpacePivotTransform, hinge.WorldSpacePivotTransform)).Orientation;
        float angle = MathF.IEEERemainder(2f * MathF.Atan2(turned.Z, turned.W), MathF.Tau);
        if (float.IsFinite(angle))
            joint.MotorTargetAngle = Math.Clamp(angle, hinge.LocalMinLimit, hinge.LocalMaxLimit);
    }
}
