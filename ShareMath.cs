using Keen.VRage.Library.Mathematics;

namespace SE2ConnectedMassFix;

/// <summary>
/// How a grid's leftover thrust is spent on the connected grids it carries. Plain math, no game state.
/// All vectors are in the thrusting grid's own axes; forces in newtons.
/// </summary>
internal static class ShareMath
{
    internal struct Result
    {
        /// <summary>The grid's own non-lift force after giving some up for lift (replaces the game's value).</summary>
        public Vector3 OwnForce;
        /// <summary>Force spent holding up the carried grids against gravity.</summary>
        public Vector3 Lift;
        /// <summary>Force spent braking the carried grids' motion.</summary>
        public Vector3 Damp;
    }

    /// <param name="ownLift">Force the game spent cancelling this grid's own gravity.</param>
    /// <param name="ownForce">Every other force the game applies this tick (input, dampening, override).</param>
    /// <param name="wantDamp">Extra dampening force wanted for the carried mass.</param>
    /// <param name="capPositive">Available thrust towards +X/+Y/+Z.</param>
    /// <param name="capNegative">Available thrust towards -X/-Y/-Z (positive numbers).</param>
    /// <param name="massRatio">Carried mass / own mass.</param>
    public static Result Share(Vector3 ownLift, Vector3 ownForce, Vector3 wantDamp,
        Vector3 capPositive, Vector3 capNegative, float massRatio)
    {
        Result r = default;
        Axis(ownLift.X, ownForce.X, wantDamp.X, capPositive.X, capNegative.X, massRatio, out r.OwnForce.X, out r.Lift.X, out r.Damp.X);
        Axis(ownLift.Y, ownForce.Y, wantDamp.Y, capPositive.Y, capNegative.Y, massRatio, out r.OwnForce.Y, out r.Lift.Y, out r.Damp.Y);
        Axis(ownLift.Z, ownForce.Z, wantDamp.Z, capPositive.Z, capNegative.Z, massRatio, out r.OwnForce.Z, out r.Lift.Z, out r.Damp.Z);
        return r;
    }

    private static void Axis(float ownLift, float ownForce, float wantDamp, float capPos, float capNeg, float ratio,
        out float force, out float lift, out float damp)
    {
        force = ownForce;
        float want = ownLift * ratio;
        lift = Fit(want, ownLift + force, capPos, capNeg);

        // Thrust is at its limit because the pilot pushes the same way: holding up the carried grids
        // comes first. The total force stays the same, but no grid is left hanging off its joint.
        float missing = want - lift;
        if (missing * force > 0f)
        {
            float moved = MathF.CopySign(MathF.Min(MathF.Abs(missing), MathF.Abs(force)), want);
            force -= moved;
            lift += moved;
        }

        damp = Fit(wantDamp, ownLift + force + lift, capPos, capNeg);
    }

    /// <summary>One axis: the game's force with its braking replaced. Each braking force counts only as far as
    /// the thrust left after holding the grid up allows, like in the game's own calculation.</summary>
    public static float Rebrake(float force, float ownLift, float oldBrake, float newBrake,
        float oldPositive, float oldNegative, float newPositive, float newNegative)
        => Fit(force - Fit(oldBrake, ownLift, oldPositive, oldNegative) + Fit(newBrake, ownLift, newPositive, newNegative),
            ownLift, newPositive, newNegative);

    /// <summary>The part of <paramref name="want"/> that still fits once <paramref name="used"/> is spent.</summary>
    private static float Fit(float want, float used, float capPos, float capNeg)
        => want >= 0f
            ? MathF.Min(want, MathF.Max(0f, capPos - used))
            : -MathF.Min(-want, MathF.Max(0f, capNeg + used));

    /// <summary>Scales <paramref name="impulse"/> down evenly until no axis is over <paramref name="limit"/>.</summary>
    public static Vector3 LimitEvenly(Vector3 impulse, Vector3 limit)
    {
        float k = 1f;
        if (MathF.Abs(impulse.X) > limit.X) k = MathF.Min(k, limit.X / MathF.Abs(impulse.X));
        if (MathF.Abs(impulse.Y) > limit.Y) k = MathF.Min(k, limit.Y / MathF.Abs(impulse.Y));
        if (MathF.Abs(impulse.Z) > limit.Z) k = MathF.Min(k, limit.Z / MathF.Abs(impulse.Z));
        return impulse * k;
    }

    public static bool IsReturningToZero(float current, float target)
        => current * target < 0f || (current > target && target > 0f) || (current < target && target < 0f);
}
