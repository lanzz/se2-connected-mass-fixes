using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.Game2.Simulation.WorldObjects.Shared.Movement;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.GameSystems.Gravity;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.CoreData;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Physics;
using Keen.VRage.Physics.Components;
using Keen.VRage.Physics.Constraints.Data;
using Keen.VRage.Physics.Data;
using SE2Core;

namespace SE2ConnectedMassFix.Game;

/// <summary>One grid in a ship made of several connected grids.</summary>
internal sealed class Member
{
    public DEntity Entity;
    public Assembly Ship = null!;
    /// <summary>Has working thrusters or gyros, so its velocity changes are shared with the whole ship.</summary>
    public bool Pusher;
    /// <summary>Has no thrust of its own: others hold it up.</summary>
    public bool Carried;
    public float Mass;
    /// <summary>Carried mass this grid's thrusters are responsible for (kg).</summary>
    public float ExtraMass;
    /// <summary>Thrust against gravity (any direction in zero g), for sharing work between grids.</summary>
    public float LiftCapacity;
    /// <summary>Whole-ship mass properties in this grid's own space.</summary>
    public RigidBodyMassProperties Combined;
    /// <summary>Own / whole-ship moment of inertia per axis, 0-1.</summary>
    public Vector3 InertiaRatio = Vector3.One;
    public float Torque;
    /// <summary>This grid's part of the ship's rotation correction (all gyro grids add up to 1).</summary>
    public float GyroShare = 1f;

    /// <summary>Mass besides its own that this grid's dampeners brake (kg). Usually ExtraMass; a flown ship
    /// also brakes the docked ships that were told to stay out of it.</summary>
    public float DampMass;
    /// <summary>Docked to a ship someone is flying: its thrusters / gyros don't work against the pilot.</summary>
    public bool QuietThrust, QuietGyros;
    /// <summary>"Match the speed of" itself, see MassFix.ThrustPrefix.</summary>
    public RelativeDampeningData Self;

    /// <summary>The speed the game reports for this grid minus the speed of the common centre of everything joined
    /// (world space). While the whole turns, that's the grid swinging around, not drift the dampeners should stop.</summary>
    public Vector3 Swing;
    /// <summary>Locked to another grid (a connector, or a locked piston or rotor): the game merges them into one
    /// physics body, and then reports this grid's speed at its origin instead of its centre of mass.</summary>
    public bool Merged;

    /// <summary>World-space force spent on lifting carried grids, and the tick it was computed.</summary>
    public Vector3 LiftWorld;
    public long LiftTick = -100;
}

internal sealed class Assembly
{
    public required Member[] Members;
    public float TotalMass;
    public float CarriedMass;
    /// <summary>Someone is flying one of the grids, and has dampeners on there.</summary>
    public bool PilotDampens;

    /// <summary>Upward acceleration the thrusters currently provide for the carried grids. Read in the
    /// gravity job, which runs before this tick's thrust job, so it uses the previous tick's lift.</summary>
    public Vector3 CarriedLift(long tick)
    {
        if (CarriedMass <= 0f)
            return Vector3.Zero;
        Vector3 sum = Vector3.Zero;
        foreach (var m in Members)
            if (m.ExtraMass > 0f && tick - m.LiftTick <= 1)
                sum += m.LiftWorld;
        return sum / CarriedMass;
    }
}

/// <summary>
/// Finds ships made of several grids joined by physics joints. Rebuilt on the server tick, between job
/// runs, and published as a snapshot that the physics jobs only read (each job writes just its own
/// grid's Lift fields).
/// </summary>
internal static class Assemblies
{
    private const int RebuildTicks = 10;

    private static volatile Dictionary<DEntity, Member> _members = new();
    private static List<Assembly> _ships = new();
    private static IPhysics? _physics;
    private static int _dirty;
    private static int _sinceRebuild;

    public static IReadOnlyList<Assembly> Ships => _ships;

    public static bool TryGet(DEntity entity, out Member member) => _members.TryGetValue(entity, out member!);

    public static void Attach(IPhysics? physics)
    {
        if (ReferenceEquals(physics, _physics))
            return;
        if (_physics != null)
            _physics.Constraints.TopologyChanged -= OnTopologyChanged;
        _physics = physics;
        if (physics != null)
            physics.Constraints.TopologyChanged += OnTopologyChanged;
        _members = new();
        _ships = new();
        _dirty = 1;
    }

    private static void OnTopologyChanged(DEntity a, DEntity b) => Interlocked.Exchange(ref _dirty, 1);

    /// <summary>Server thread, before the scene's jobs run.</summary>
    public static void Update(Session server)
    {
        if (_physics == null)
            return;
        if (Interlocked.Exchange(ref _dirty, 0) == 0 && ++_sinceRebuild < RebuildTicks)
            return;
        _sinceRebuild = 0;
        Rebuild(server);
    }

    private static void Rebuild(Session server)
    {
        var old = _members;
        var members = new Dictionary<DEntity, Member>();
        var ships = new List<Assembly>();
        var visited = new HashSet<DEntity>();
        var found = new List<DEntity>();
        var joints = new List<(DEntity, DEntity)>();
        var flown = DockedShips.FindFlown(server);
        Scene scene = server.Scene;

        foreach (var grid in server.GetEntitiesOfType<CubeGridComponent>())
        {
            DEntity root = grid.DEntity;
            if (visited.Contains(root) || !_physics!.HasBody(root))
                continue;
            found.Clear();
            joints.Clear();
            bool free = Collect(scene, root, visited, found, joints);
            if (free && found.Count > 1 && Build(scene, found, old) is { } ship)
            {
                ships.Add(ship);
                if (flown.Count > 0)
                    DockedShips.Quiet(server, ship, joints, flown);
                foreach (var m in ship.Members)
                    members[m.Entity] = m;
            }
        }

        _ships = ships;
        _members = members;

        // A grid that is no longer carried must get its full gravity back right away.
        foreach (var (entity, m) in old)
            if (m.Carried && (!members.TryGetValue(entity, out var now) || !now.Carried))
                RefreshGravity(scene, entity);
    }

    /// <summary>All grids joined to <paramref name="root"/>. False if any joined body is static (a
    /// station or terrain holds the ship; the game stops its thrust and the joints do the work).</summary>
    private static bool Collect(Scene scene, DEntity root, HashSet<DEntity> visited, List<DEntity> found,
        List<(DEntity, DEntity)> joints)
    {
        bool free = true;
        var pending = new Stack<DEntity>();
        pending.Push(root);
        visited.Add(root);
        while (pending.TryPop(out var current))
        {
            if (!scene.IsEntityAlive(current))
                continue;
            var data = new DEntityContext(scene, current);
            if (!data.Has<DynamicTag>())
            {
                // Don't walk through a station: two ships docked to it are not one ship.
                free = false;
                if (current != root)
                    visited.Remove(current);
                continue;
            }
            if (data.Has<ImpulsePropagationData>()) // the game puts this on every grid body
                found.Add(current);
            if (!_physics!.HasBody(current))
                continue;
            using var joined = Keen.VRage.Library.Memory.Buffer.Inline8<DEntity>("ConnectedMassFix");
            _physics.GetDirectlyConnectedBodies(current, joined);
            foreach (var other in joined.Data)
            {
                joints.Add((current, other));
                if (visited.Add(other))
                    pending.Push(other);
            }
        }
        return free;
    }

    private static Assembly? Build(Scene scene, List<DEntity> grids, Dictionary<DEntity, Member> old)
    {
        var parts = new (RigidBodyMassProperties Mass, WorldTransform Transform)[grids.Count];
        var members = new Member[grids.Count];
        var weights = new float[grids.Count];
        float total = 0f, carried = 0f, weightSum = 0f;

        for (int i = 0; i < grids.Count; i++)
        {
            var data = new DEntityContext(scene, grids[i]);
            if (!data.TryGet<RigidBodyMassProperties>(out var mass) || !(mass.InvMass > 0f)
                || !data.TryGet<WorldTransform>(out var transform)
                || data.Has<ConnectedToStaticEntity>())
                return null;
            parts[i] = (mass, transform);

            data.TryGet<MaxThrustData>(out var thrust);
            data.TryGet<MaxTorqueData>(out var torque);
            float push = Sum(thrust.Regular.Positive) + Sum(thrust.Regular.Negative);
            var m = members[i] = new Member
            {
                Entity = grids[i],
                Self = new RelativeDampeningData { Target = grids[i] },
                Mass = mass.Mass,
                Carried = push <= 0f,
                Pusher = push > 0f || torque.MaxTorque > 0f,
                Torque = torque.MaxTorque,
            };
            if (old.TryGetValue(grids[i], out var before))
            {
                m.LiftWorld = before.LiftWorld;
                m.LiftTick = before.LiftTick;
            }
            total += m.Mass;
            if (m.Carried)
                carried += m.Mass;
            else
                weightSum += weights[i] = LiftCapacity(data, thrust, transform);
        }

        foreach (var m in members)
            m.Merged = IsMerged(_physics!, m.Entity);

        var ship = new Assembly { Members = members, TotalMass = total, CarriedMass = carried };
        Span<(RigidBodyMassProperties, RelativeTransform)> elements = new (RigidBodyMassProperties, RelativeTransform)[grids.Count];
        for (int i = 0; i < members.Length; i++)
        {
            var m = members[i];
            m.Ship = ship;
            if (weightSum > 0f)
                m.DampMass = m.ExtraMass = carried * weights[i] / weightSum;
            m.LiftCapacity = weights[i];
            if (!m.Pusher)
                continue;
            for (int k = 0; k < members.Length; k++)
                elements[k] = (parts[k].Mass, k == i
                    ? RelativeTransform.Identity
                    : (RelativeTransform)WorldTransform.GetRelativeTransform(parts[k].Transform, parts[i].Transform));
            m.Combined = _physics!.Colliders.ComputeTotalMass(elements);
            m.InertiaRatio = InertiaRatio(parts[i].Mass, m.Combined);
        }
        return ship;
    }

    /// <summary>Thrust a grid has against gravity (any direction in zero g): its share of the carried mass.</summary>
    private static float LiftCapacity(DEntityContext data, in MaxThrustData thrust, in WorldTransform transform)
    {
        float all = Sum(thrust.Regular.Positive) + Sum(thrust.Regular.Negative);
        if (data.TryGet<GravityEffectData>(out var gravity) && gravity.GravitySum.LengthSquared() > 0.01f)
        {
            Vector3 up = WorldTransform.TransformDirectionInv(-gravity.GravitySum.GetNormalized(), transform);
            // The tiny extra term keeps the share defined when no grid has any upward thrust.
            return thrust.Regular.SampleVector(in up).Length() + all * 1e-4f;
        }
        return all;
    }

    private static Vector3 InertiaRatio(in RigidBodyMassProperties own, in RigidBodyMassProperties combined)
    {
        // Only the diagonal: angular velocity change about each grid axis for a unit torque.
        Vector3 a = new(Response(own, Vector3.UnitX).X, Response(own, Vector3.UnitY).Y, Response(own, Vector3.UnitZ).Z);
        Vector3 b = new(Response(combined, Vector3.UnitX).X, Response(combined, Vector3.UnitY).Y, Response(combined, Vector3.UnitZ).Z);
        Vector3 r = b / a;
        return r.IsValid() ? Vector3.Clamp(r, new Vector3(0.001f), Vector3.One) : Vector3.One;

        static Vector3 Response(in RigidBodyMassProperties m, Vector3 torque)
            => Vector3.Transform((m.InvInertiaMajorAxisRotation * torque) * m.InvInertiaTensor, m.InertiaMajorAxisRotation);
    }

    /// <summary>
    /// Several grids with gyros: each would correct the whole ship's rotation and together they'd
    /// overcorrect. The grids being steered split the job by torque and the others stay out of it
    /// (their own target is "don't turn"). With nobody steering, all of them split the braking.
    /// </summary>
    public static void ShareGyros(Scene scene)
    {
        foreach (var ship in _ships)
        {
            float all = 0f, steered = 0f;
            int count = 0;
            foreach (var m in ship.Members)
            {
                if (m.QuietGyros)
                    m.GyroShare = 0f;
                if (m.Torque <= 0f || m.QuietGyros)
                    continue;
                count++;
                all += m.Torque;
                if (IsSteered(scene, m.Entity))
                    steered += m.Torque;
            }
            if (count < 2)
                continue;
            foreach (var m in ship.Members)
                if (m.Torque > 0f && !m.QuietGyros)
                    m.GyroShare = steered <= 0f ? m.Torque / all : IsSteered(scene, m.Entity) ? m.Torque / steered : 0f;
        }
    }

    public static bool IsMerged(IPhysics physics, DEntity grid)
    {
        using var locked = Keen.VRage.Library.Memory.Buffer.Inline8<DEntity>("ConnectedMassFix");
        return physics.GetDirectlyConnectedBodies<ISharedMotionConstraint>(grid, locked) && locked.Count > 0;
    }

    /// <summary>The real speed of a grid's centre of mass (see <see cref="Member.Merged"/>).</summary>
    public static Vector3 CentreSpeed(DEntityContext data, in RigidBodyData body, in RigidBodyMassProperties own, bool merged)
        => merged && data.TryGet<WorldTransform>(out var at)
            ? body.LinearVelocity + body.AngularVelocity.Cross(WorldTransform.TransformDirection(own.CenterOfMass, at))
            : body.LinearVelocity;

    /// <summary>Every tick, before the thrust jobs.</summary>
    public static void FindSwing(Scene scene)
    {
        foreach (var ship in _ships)
        {
            Vector3 momentum = Vector3.Zero;
            float mass = 0f;
            foreach (var m in ship.Members)
                if (scene.IsEntityAlive(m.Entity) && new DEntityContext(scene, m.Entity) is var data && data.TryGet<RigidBodyData>(out var body))
                {
                    data.TryGet<RigidBodyMassProperties>(out var own);
                    momentum += CentreSpeed(data, body, own, m.Merged) * m.Mass;
                    mass += m.Mass;
                }
            foreach (var m in ship.Members)
            {
                m.Swing = Vector3.Zero;
                if (mass > 0f && scene.IsEntityAlive(m.Entity) && new DEntityContext(scene, m.Entity).TryGet<RigidBodyData>(out var body)
                    && body.LinearVelocity - momentum / mass is var swing && swing.IsValid())
                    m.Swing = swing;
            }
        }
    }

    private static bool IsSteered(Scene scene, DEntity entity)
    {
        if (!scene.IsEntityAlive(entity))
            return false;
        var data = new DEntityContext(scene, entity);
        return data.Has<TargetControlData>()
            || (data.TryGet<AngularControlData>(out var control) && control.TargetAngularVelocity.LengthSquared() > 1e-8f);
    }

    private static float Sum(Vector3 v) => v.X + v.Y + v.Z;

    /// <summary>Makes the game recompute this grid's gravity on the coming tick.</summary>
    public static void RefreshGravity(Scene scene, DEntity entity)
    {
        if (!scene.IsEntityAlive(entity))
            return;
        var data = new DEntityContext(scene, entity);
        if (data.Has<GravityEffectData>())
            data.GetWritePtr<GravityEffectData>();
    }
}
