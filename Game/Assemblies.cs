using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.Game2.Simulation.WorldObjects.Shared.Movement;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.GameSystems.Gravity;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.CoreData;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Physics;
using Keen.VRage.Physics.Components;
using Keen.VRage.Physics.Constraints.Data;
using Keen.VRage.Physics.Data;

namespace SE2ConnectedMassFix.Game;

/// <summary>One grid in a ship made of several connected grids.</summary>
internal sealed class Member
{
    public DEntity Entity;
    public Assembly Ship = null!;
    /// <summary>Has working thrusters or gyros, so its velocity changes are shared with the whole ship.</summary>
    public bool Pusher;
    public float Mass;
    /// <summary>Thrust against gravity (any direction in zero g). Zero without thrusters.</summary>
    public float LiftCapacity;
    /// <summary>Whole-ship mass properties in this grid's own space.</summary>
    public RigidBodyMassProperties Combined;
    /// <summary>Own / whole-ship moment of inertia per axis, 0-1.</summary>
    public Vector3 InertiaRatio = Vector3.One;
    public float Torque;
    /// <summary>This grid's part of the ship's rotation correction (all gyro grids add up to 1).</summary>
    public float GyroShare = 1f;
    /// <summary>Locked to another grid (a connector, or a locked piston or rotor): the game merges them into one
    /// physics body, and then reports this grid's speed at its origin instead of its centre of mass.</summary>
    public bool Merged;

    /// <summary>The ship this grid is a part of.</summary>
    public Unit Unit = null!;
    /// <summary>Its gyros don't work against the pilot: on a ship docked to the flown one, and on the flown
    /// ship's other grids (the pilot's grid uses their torque instead).</summary>
    public bool QuietGyros;
    /// <summary>Someone is flying from a seat on this grid.</summary>
    public bool Flown;
    /// <summary>On a flown grid: gyro torque and mass of the other grids it controls (the main grid too, if
    /// the seat is on a subgrid).</summary>
    public float SubgridTorque, SubgridMass;

    /// <summary>From ThrustPlan, new every tick. Planned: the game's own thrust calculation is replaced.
    /// PlanForce: push besides holding the ship up (N); PlanFlames: all thrust as a fraction of the grid's most;
    /// both along its own axes. Relief: the part of gravity the thrusters cancel for this grid (m/s2, world).</summary>
    public bool Planned;
    public Vector3 PlanForce, PlanFlames, Relief;
    /// <summary>Handed to the thrust job: a real thruster override plus PlanForce.</summary>
    public OverriddenThrustData Forced;
    /// <summary>What the pilot can turn the ship with.</summary>
    public float AllTorque => Torque + SubgridTorque;
}

/// <summary>
/// One ship: grids joined by pistons, rotors and hinges. They hover and brake as one, whoever has the
/// thrusters. Ships docked with connectors or magnets are separate units.
/// </summary>
internal sealed class Unit
{
    public required List<Member> Members;
    public float Mass, LiftCapacity;
    /// <summary>The grid not mounted on another. Its dampener setting counts for the ship while nobody flies.</summary>
    public Member Main = null!;
    public Member? Pilot;
    /// <summary>Docked to a ship someone is flying: holds itself up, but doesn't brake against the pilot.</summary>
    public bool Quiet;
    /// <summary>Mass its dampeners brake (kg): itself, and docked ships that can't or shouldn't.</summary>
    public float BrakedMass;
    /// <summary>Docked ships that can't or don't hold themselves up, and which part of their weight this ship holds.</summary>
    public readonly List<(Unit Ship, float Share)> Carries = new();
}

internal sealed class Assembly
{
    public required Member[] Members;
    public List<Unit> Units = new();
    public float TotalMass;
    /// <summary>Speed of the common centre of mass, new every tick. While the whole turns, the grids swing around
    /// that centre, and the dampeners shouldn't brake the swing.</summary>
    public Vector3 Speed;
    /// <summary>Someone is flying one of the grids, and has dampeners on there.</summary>
    public bool PilotDampens;
}

/// <summary>
/// Finds ships made of several grids joined by physics joints. Rebuilt on the server tick, between job
/// runs, and published as a snapshot that the physics jobs only read (ThrustPlan fills in the
/// Plan fields before the jobs start).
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
        FlownShips.Reset();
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
        var flown = FlownShips.FindFlown(server);
        var links = FlownShips.FindLinks(server);
        Scene scene = server.Scene;

        foreach (var grid in server.GetEntitiesOfType<CubeGridComponent>())
        {
            DEntity root = grid.DEntity;
            if (visited.Contains(root) || !_physics!.HasBody(root))
                continue;
            found.Clear();
            joints.Clear();
            bool free = Collect(scene, root, visited, found, joints);
            if (free && found.Count > 1 && Build(scene, found, flown) is { } ship)
            {
                ships.Add(ship);
                FlownShips.Assign(ship, joints, links, flown, old);
                foreach (var m in ship.Members)
                    members[m.Entity] = m;
            }
        }

        _ships = ships;
        _members = members;
        FlownShips.OtherGyrosInUse = ships.Any(s => s.Members.Any(m => m.SubgridTorque > 0f));

        // A grid that is no longer held up as part of a ship must get its full gravity back right away.
        foreach (var (entity, m) in old)
            if (m.Relief != Vector3.Zero && !members.ContainsKey(entity))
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

    private static Assembly? Build(Scene scene, List<DEntity> grids, HashSet<DEntity> flown)
    {
        var parts = new (RigidBodyMassProperties Mass, WorldTransform Transform)[grids.Count];
        var members = new Member[grids.Count];
        float total = 0f;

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
                Mass = mass.Mass,
                LiftCapacity = push > 0f ? LiftCapacity(data, thrust, transform, push) : 0f,
                // A flown grid may turn the ship with only its subgrids' gyros.
                Pusher = push > 0f || torque.MaxTorque > 0f || flown.Contains(grids[i]),
                Torque = torque.MaxTorque,
                Merged = IsMerged(_physics!, grids[i]),
            };
            total += m.Mass;
        }

        var ship = new Assembly { Members = members, TotalMass = total };
        Span<(RigidBodyMassProperties, RelativeTransform)> elements = new (RigidBodyMassProperties, RelativeTransform)[grids.Count];
        for (int i = 0; i < members.Length; i++)
        {
            var m = members[i];
            m.Ship = ship;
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

    /// <summary>Thrust a grid has against gravity (any direction in zero g). <paramref name="all"/>: in all directions together.</summary>
    private static float LiftCapacity(DEntityContext data, in MaxThrustData thrust, in WorldTransform transform, float all)
    {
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
        return r.IsValid() ? Vector3.Clamp(r, new Vector3(1e-7f), Vector3.One) : Vector3.One;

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
                if (m.AllTorque <= 0f || m.QuietGyros)
                    continue;
                count++;
                all += m.AllTorque;
                if (IsSteered(scene, m.Entity))
                    steered += m.AllTorque;
            }
            if (count < 2)
                continue;
            foreach (var m in ship.Members)
                if (m.AllTorque > 0f && !m.QuietGyros)
                    m.GyroShare = steered <= 0f ? m.AllTorque / all : IsSteered(scene, m.Entity) ? m.AllTorque / steered : 0f;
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

    /// <summary>Every tick, before thrust is worked out.</summary>
    public static void FindSpeeds(Scene scene)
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
            ship.Speed = mass > 0f ? momentum / mass : Vector3.Zero;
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

    /// <summary>For every grid of every ship.</summary>
    public static void RefreshGravity(Scene scene)
    {
        foreach (var ship in _ships)
            foreach (var m in ship.Members)
                RefreshGravity(scene, m.Entity);
    }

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
