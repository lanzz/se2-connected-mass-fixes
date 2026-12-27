using System.Reflection;
using Keen.Game2.Simulation;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.Game2.Simulation.WorldObjects.Shared.Movement;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.GameSystems.Gravity;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Physics.Data;
using SE2Core;

namespace SE2ConnectedMassFix.Game;

/// <summary>
/// Thrust for ships made of several grids, flown or not. The game would work out hovering, input, braking and
/// speed limit for each grid alone, in that grid's own directions: grids without enough lift hang off the
/// others, and with a turned pod or seat the total pushes askew. Here the ship is treated as one grid lined up
/// with the seat (or the main grid): first its thrusters hold up all of it, then the game's own formulas for
/// the rest run once, and ThrustBalance splits the force over the thrusters so that it points where it should.
/// A ship too weak for its weight still sinks. MassFix's hooks apply the result.
/// Server thread, every tick, before the scene's jobs.
/// </summary>
internal static class ThrustPlan
{
    private delegate Vector3 InputThrustFn(bool dampening, Vector3 input, in Thrust6Directions maxThrust, Vector3 linearVelocityLocal,
        in RigidBodyMassProperties massData, Optional<SoftSpeedLimitData> speedLimit, MovementDefinition movement);
    private delegate Vector3 SpeedLimitFn(Vector3 thrust, in Thrust6Directions remainingAvailableThrust, Vector3 linearVelocityLocal,
        SoftSpeedLimitData speedLimit, in RigidBodyMassProperties massData);

    private static InputThrustFn _inputThrust = null!;
    private static SpeedLimitFn _speedLimit = null!;
    private static readonly ThrustBalance Balance = new();
    private static readonly List<(Member Grid, MaxThrustData Thrust, Vector3 Hold)> Thrusting = new();

    public static void Declare(Feature f)
    {
        var input = f.NeedMethod(typeof(ThrustComponent), "ComputeInputThrust") as MethodInfo;
        var limit = f.NeedMethod(typeof(ThrustComponent), "ClampThrustToSpeedLimit") as MethodInfo;
        f.Need("speed limit helper signatures", () =>
        {
            _inputThrust = input!.CreateDelegate<InputThrustFn>();
            _speedLimit = limit!.CreateDelegate<SpeedLimitFn>();
            return true;
        });
    }

    public static void Update(Scene scene)
    {
        foreach (var ship in Assemblies.Ships)
            foreach (var m in ship.Members)
            {
                m.Planned = false;
                m.Relief = m.PlanForce = m.PlanFlames = Vector3.Zero;
            }
        foreach (var ship in Assemblies.Ships)
        {
            FlownShips.ShareWeight(scene, ship);
            foreach (var unit in ship.Units)
                if (unit.LiftCapacity > 0f)
                    Plan(scene, ship, unit);
        }
    }

    private static void Plan(Scene scene, Assembly ship, Unit unit)
    {
        if (Driver(scene, unit) is not { } driver)
            return;
        var seat = new DEntityContext(scene, driver.Entity);
        if (!seat.TryGet<WorldTransform>(out var frame))
            return;
        MovementDefinition? definition = seat.TryGet<MovementData>(out var flight) ? flight.Definition.Value : null;
        seat.TryGet<ControlData>(out var control);
        bool dampening = seat.Has<DampeningData>();
        bool brakes = dampening && !unit.Quiet;
        bool holds = GameFeatureConfig.ThrustAlwaysDampensGravity || (dampening && (!unit.Quiet || ship.PilotDampens));
        Vector3 reference = Vector3.Zero;
        if (brakes && seat.TryGet<RelativeDampeningData>(out var relative) && scene.IsEntityAlive(relative.Target)
            && new DEntityContext(scene, relative.Target).TryGet<RigidBodyData>(out var target))
            reference = target.LinearVelocity;

        float mass = 0f;
        Vector3 momentum = Vector3.Zero, forced = Vector3.Zero;
        Member? strongest = null;
        Thrusting.Clear();
        Balance.Clear();
        foreach (var m in unit.Members)
            if (scene.IsEntityAlive(m.Entity) && new DEntityContext(scene, m.Entity).TryGet<RigidBodyData>(out var body))
            {
                momentum += body.LinearVelocity * m.Mass;
                mass += m.Mass;
            }
        if (!(mass > 0f))
            return;
        // Every grid gets the ship's speed, not its own. It decides which thrusters may brake at several times normal
        // thrust, and on a ship that's almost still, jitter would give that to one side and not the other.
        Vector3 speedOfShip = momentum / mass - reference;
        foreach (var m in unit.Members)
        {
            if (!scene.IsEntityAlive(m.Entity))
                continue;
            var data = new DEntityContext(scene, m.Entity);
            if (!data.TryGet<WorldTransform>(out var at))
                continue;
            if (m.LiftCapacity <= 0f || !data.TryGet<MaxThrustData>(out var thrust) || !data.TryGet<MovementData>(out var movement))
                continue;
            definition ??= movement.Definition.Value;
            data.TryGet<GravityEffectData>(out var gravity);
            Vector3 g = WorldTransform.TransformDirectionInv(gravity.GravitySum, at);
            var available = MassFix.Available(in thrust, WorldTransform.TransformDirectionInv(speedOfShip, at), in g, in movement);
            if (data.TryGet<OverriddenThrustData>(out var forcedHere) && forcedHere.DirectionalThrust != Vector3.Zero)
            {
                available = available.ShiftByVector(-forcedHere.DirectionalThrust);
                forced += Turn(forcedHere.DirectionalThrust, at, frame);
            }
            Balance.AddGrid(Turn(Vector3.UnitX, at, frame), Turn(Vector3.UnitY, at, frame), Turn(Vector3.UnitZ, at, frame),
                available.Positive, available.Negative, thrust.Regular.Positive, thrust.Regular.Negative);
            Thrusting.Add((m, thrust, Vector3.Zero));
            if (strongest == null || m.LiftCapacity > strongest.LiftCapacity)
                strongest = m;
        }
        if (strongest == null || definition == null)
            return;

        if (holds)
            HoldUp(scene, unit, strongest, frame);
        for (int i = 0; i < Thrusting.Count; i++)
            Thrusting[i] = Thrusting[i] with { Hold = Balance.Used(i) };
        Balance.Hold();

        // From here on as the game does for one grid, in the seat's directions.
        var whole = new RigidBodyMassProperties { InvMass = 1f / unit.BrakedMass };
        Vector3 velocity = WorldTransform.TransformDirectionInv(speedOfShip, frame);
        Vector3 pressed = Vector3.Sign(control.Movement, 0.001f);
        Vector3 brake = brakes ? MassFix.Braking(in whole, velocity, definition) : Vector3.Zero;
        float slight = forced.Length() * 0.05f;
        brake = new Vector3(Brake(pressed.X, forced.X, brake.X), Brake(pressed.Y, forced.Y, brake.Y), Brake(pressed.Z, forced.Z, brake.Z));
        bool limited = seat.TryGet<SoftSpeedLimitData>(out var speed) && brakes;
        if (pressed != Vector3.Zero || brake != Vector3.Zero || (limited && forced != Vector3.Zero))
        {
            var most = new Thrust6Directions(
                new Vector3(Balance.Solve(Vector3.UnitX), Balance.Solve(Vector3.UnitY), Balance.Solve(Vector3.UnitZ)),
                new Vector3(Balance.Solve(-Vector3.UnitX), Balance.Solve(-Vector3.UnitY), Balance.Solve(-Vector3.UnitZ)));
            Optional<SoftSpeedLimitData> limit = limited ? new Optional<SoftSpeedLimitData>(in speed) : default;
            Vector3 force = most.Clamp(brake + _inputThrust(brakes, control.Movement, in most, velocity, in whole, limit, definition));
            if (limited)
                force = _speedLimit(force + forced, most.ShiftByVector(-force), velocity, speed, in whole) - forced;
            if (force.IsValid())
                Balance.Push(force);
            Balance.Settle();
        }

        for (int i = 0; i < Thrusting.Count; i++)
        {
            var (m, thrust, hold) = Thrusting[i];
            Vector3 all = Balance.Used(i), max = thrust.Regular.SignSelectAbs(in all);
            m.PlanForce = all - hold;      // the hold is taken off the grids' gravity instead
            m.PlanFlames = new Vector3(Fraction(all.X, max.X), Fraction(all.Y, max.Y), Fraction(all.Z, max.Z));
            m.Planned = true;
        }

        float Brake(float key, float by, float value) => key != 0f || MathF.Abs(by) > slight ? 0f : value;
        static float Fraction(float value, float max) => max > 0f ? value / max : 0f;
    }

    /// <summary>Whose directions, input and settings count for the ship: the pilot's grid, or else one that something
    /// other than a player steers, or else the main grid.</summary>
    private static Member? Driver(Scene scene, Unit unit)
    {
        if (unit.Pilot != null && scene.IsEntityAlive(unit.Pilot.Entity))
            return unit.Pilot;
        foreach (var m in unit.Members)
            if (scene.IsEntityAlive(m.Entity) && new DEntityContext(scene, m.Entity).TryGet<ControlData>(out var control)
                && control.Movement.LengthSquared() > 1e-6f)
                return m;
        return scene.IsEntityAlive(unit.Main.Entity) ? unit.Main : null;
    }

    /// <summary>Spends thrust on the weight of the whole ship and what it carries, and takes the same part of gravity
    /// off every grid. So no grid hangs off another, whichever of them has the thrusters.</summary>
    private static void HoldUp(Scene scene, Unit unit, Member strongest, in WorldTransform frame)
    {
        float mass = 0f;
        Vector3 weight = Vector3.Zero;      // world, upwards
        foreach (var (m, share) in Held())
        {
            weight -= Gravity(m) * (m.Mass * share);
            mass += m.Mass * share;
        }
        if (!(weight.LengthSquared() > 0f) || !new DEntityContext(scene, strongest.Entity).TryGet<WorldTransform>(out var at))
            return;
        Vector3 lift = WorldTransform.TransformDirection(Balance.PushByAxis(WorldTransform.TransformDirectionInv(weight, frame),
            ThrustBalance.OnAxis(Turn(Vector3.UnitX, at, frame)), ThrustBalance.OnAxis(Turn(Vector3.UnitY, at, frame)),
            ThrustBalance.OnAxis(Turn(Vector3.UnitZ, at, frame))), frame);
        if (!lift.IsValid())
            return;
        // Exactly all of it when there's enough thrust, so a hovering ship stands still.
        float part = Math.Clamp(lift.Dot(weight) / weight.LengthSquared(), 0f, 1f);
        if (part > 0.9999f)
            part = 1f;
        Vector3 rest = part == 1f ? Vector3.Zero : (lift - weight * part) / mass;
        foreach (var (m, share) in Held())
            m.Relief += (rest - Gravity(m) * part) * share;

        IEnumerable<(Member, float)> Held()
        {
            foreach (var m in unit.Members)
                yield return (m, 1f);
            foreach (var (other, share) in unit.Carries)
                foreach (var m in other.Members)
                    yield return (m, share);
        }
        Vector3 Gravity(Member m) => scene.IsEntityAlive(m.Entity)
            && new DEntityContext(scene, m.Entity).TryGet<GravityEffectData>(out var gravity) ? gravity.GravitySum : Vector3.Zero;
    }

    private static Vector3 Turn(Vector3 direction, in WorldTransform from, in WorldTransform to) =>
        WorldTransform.TransformDirectionInv(WorldTransform.TransformDirection(direction, from), to);
}
