using Keen.VRage.Library.Mathematics;

namespace SE2ConnectedMassFix;

/// <summary>Small sums for turning a ship. Plain math, no game state.</summary>
internal static class ShareMath
{
    /// <summary>Scales <paramref name="impulse"/> down evenly until no axis is over <paramref name="limit"/>.</summary>
    public static Vector3 LimitEvenly(Vector3 impulse, Vector3 limit)
    {
        float k = 1f;
        if (MathF.Abs(impulse.X) > limit.X) k = MathF.Min(k, limit.X / MathF.Abs(impulse.X));
        if (MathF.Abs(impulse.Y) > limit.Y) k = MathF.Min(k, limit.Y / MathF.Abs(impulse.Y));
        if (MathF.Abs(impulse.Z) > limit.Z) k = MathF.Min(k, limit.Z / MathF.Abs(impulse.Z));
        return impulse * k;
    }

    /// <summary>The game also limits aimed turning by the grid's own mass squared, so that light grids don't
    /// twitch. How much higher that limit is with <paramref name="extraMass"/> counted in (1 = not limited).</summary>
    public static float MassLimitGain(float torque, float ownMass, float extraMass, float coefficient)
    {
        float whole = ownMass + extraMass;
        float own = MathF.Min(torque, coefficient * ownMass * ownMass);
        return own > 0f ? MathF.Min(torque, coefficient * whole * whole) / own : 1f;
    }

    public static bool IsReturningToZero(float current, float target)
        => current * target < 0f || (current > target && target > 0f) || (current < target && target < 0f);
}
