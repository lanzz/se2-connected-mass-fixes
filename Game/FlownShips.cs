using Keen.Game2.Simulation;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.GameSystems.Gravity;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Utils;

namespace SE2ConnectedMassFix.Game;

/// <summary>
/// Splits everything joined together into ships, and works out who does what. Server thread, before the
/// scene's jobs.
///
///  - One ship: grids joined by pistons, rotors and hinges, flown or not. ThrustPlan holds it up and
///    brakes it as a whole. A pilot also turns it with the torque of all its gyros (where a gyro sits makes
///    no difference to how it turns a ship).
///  - Docked ships are separate. Each runs its own dampeners, so they'd brake against a pilot. They stay out
///    of it while someone flies the ship they're docked to. Every flown ship keeps its dampeners; with several
///    pilots there is no order of priority.
/// </summary>
internal static class FlownShips
{
    /// <summary>Someone is turning a ship with gyros on other grids than the seat's. Read by AimMarker.</summary>
    public static volatile bool OtherGyrosInUse;

    private static readonly StringId PassengerSeat = StringId.Get("PassengerSeat");

    /// <summary>Grids with someone in a cockpit (passenger seats have a CockpitComponent too). Also remembered for
    /// ShareDampenerSwitch.</summary>
    public static HashSet<DEntity> FindFlown(Session server)
    {
        var flown = new HashSet<DEntity>();
        foreach (var cockpit in server.GetEntitiesOfType<CockpitComponent>())
            if (cockpit.TryGet<SeatComponent>() is { HasPilot: true } seat && seat.SeatType.Id != PassengerSeat
                && cockpit.TryGet<CubeBlockComponent>()?.Grid is { } grid)
                flown.Add(grid.DEntity);
        _seated = flown;
        return flown;
    }

    public static void Assign(Assembly ship, List<(DEntity A, DEntity B)> joints, Links links,
        HashSet<DEntity> flown, Dictionary<DEntity, Member> old)
    {
        var members = ship.Members.ToDictionary(m => m.Entity);
        foreach (var start in ship.Members)
        {
            if (start.Unit != null!)
                continue;
            var unit = start.Unit = new Unit { Members = new() { start } };
            for (int i = 0; i < unit.Members.Count; i++)      // grows while it runs
                foreach (var (a, b) in joints)     // holds both directions
                    if (a == unit.Members[i].Entity && !links.Docks.Contains((a, b)) && members.TryGetValue(b, out var next)
                        && next.Unit == null!)
                    {
                        next.Unit = unit;
                        unit.Members.Add(next);
                    }
            foreach (var m in unit.Members)
            {
                unit.Mass += m.Mass;
                unit.LiftCapacity += m.LiftCapacity;
                if (!flown.Contains(m.Entity))
                    continue;
                m.Flown = true;
                unit.Pilot ??= m;
            }
            var before = unit.Members.Where(m => old.TryGetValue(m.Entity, out var was) && was.Unit.Main == was).Select(m => m.Entity).ToHashSet();
            var mains = SubgridOrder.FindMains(unit.Members.Select(m => (m.Entity, m.Mass)).ToList(), links.Mounts, before);
            unit.Main = mains.TryGetValue(start.Entity, out var main) ? members[main] : start;
            ship.Units.Add(unit);
        }

        foreach (var unit in ship.Units)
            if (unit.Pilot is { } pilot)
                foreach (var m in unit.Members)
                    if (!m.Flown)
                    {
                        m.QuietGyros = true;
                        pilot.SubgridTorque += m.Torque;
                        pilot.SubgridMass += m.Mass;
                    }

        // Only leave to the flown ships what they can do: with no thrusters there, nobody would brake.
        var pilots = ship.Units.Where(u => u.Pilot != null).ToList();
        float flownLift = pilots.Sum(u => u.LiftCapacity), flownMass = pilots.Sum(u => u.Mass);
        bool turns = pilots.Any(u => u.Members.Any(m => m.Torque > 0f));
        float lift = ship.Units.Sum(u => u.LiftCapacity);
        foreach (var unit in ship.Units)
        {
            if (turns && unit.Pilot == null)
                foreach (var m in unit.Members)
                    m.QuietGyros = true;
            if (unit.LiftCapacity <= 0f)
                continue;
            unit.BrakedMass = unit.Mass;
            foreach (var other in ship.Units)
                if (other.LiftCapacity <= 0f && flownLift <= 0f)
                    unit.BrakedMass += other.Mass * unit.LiftCapacity / lift;
            if (flownLift <= 0f)
                continue;
            unit.Quiet = unit.Pilot == null;
            if (!unit.Quiet)
                unit.BrakedMass += (ship.TotalMass - flownMass) * unit.LiftCapacity / flownLift;
        }
    }

    /// <summary>Docked ships hold up their own weight. What one can't (no or too weak thrusters) or doesn't (dampeners
    /// off) is shared by those that do and have thrust to spare. Every tick, so that a dampener switch never leaves
    /// weight held twice or not at all.</summary>
    public static void ShareWeight(Scene scene, Assembly ship)
    {
        ship.PilotDampens = false;
        bool someoneFlies = false;
        foreach (var unit in ship.Units)
        {
            unit.Carries.Clear();
            someoneFlies |= unit.Pilot != null && unit.LiftCapacity > 0f;
            foreach (var m in unit.Members)
                ship.PilotDampens |= m.Flown && Dampens(m);
        }
        if (ship.Units.Count < 2)
            return;
        var need = new List<(Unit Unit, float Part)>();
        var spare = new List<(Unit Unit, float Thrust)>();
        foreach (var unit in ship.Units)
        {
            bool holds = unit.LiftCapacity > 0f && (GameFeatureConfig.ThrustAlwaysDampensGravity
                || (Dampens(unit.Pilot ?? unit.Main)
                    && (!someoneFlies || unit.Pilot != null || ship.PilotDampens)));
            float weight = scene.IsEntityAlive(unit.Main.Entity) && new DEntityContext(scene, unit.Main.Entity).TryGet<GravityEffectData>(out var gravity)
                ? gravity.GravitySum.Length() * unit.Mass : 0f;
            if (!holds)
                need.Add((unit, 1f));
            else if (unit.LiftCapacity < weight)
                need.Add((unit, 1f - unit.LiftCapacity / weight));
            else
                spare.Add((unit, unit.LiftCapacity - weight));
        }
        float all = spare.Sum(s => s.Thrust);
        if (all > 0f)
            foreach (var (unit, thrust) in spare)
                foreach (var (other, part) in need)
                    unit.Carries.Add((other, part * thrust / all));

        bool Dampens(Member m) => scene.IsEntityAlive(m.Entity) && new DEntityContext(scene, m.Entity).Has<DampeningData>();
    }

    /// <summary>The dampener setting of each grid someone flies from: as it was when they sat down, or as last
    /// shared with the ship. Kept while the ship is parked on something static (it isn't in Assemblies then),
    /// so a switch made there is shared once it's free.</summary>
    private static readonly Dictionary<DEntity, bool> Switches = new();
    private static HashSet<DEntity> _seated = new();

    /// <summary>For a new world, or none.</summary>
    public static void Reset()
    {
        OtherGyrosInUse = false;
        Switches.Clear();
        _seated = new();
    }

    /// <summary>
    /// The game's dampener key switches only the grid with the seat. When that changes while someone sits
    /// there, all grids of the ship get the same setting, for real: every seat shows it, and it stays after
    /// the pilot leaves. Sitting down changes nothing by itself. Docked ships keep their own.
    /// </summary>
    public static void ShareDampenerSwitch(Scene scene)
    {
        foreach (var left in Switches.Keys.Where(g => !_seated.Contains(g)).ToArray())
            Switches.Remove(left);
        foreach (var grid in _seated)
            if (!Switches.ContainsKey(grid) && scene.IsEntityAlive(grid))
                Switches[grid] = new DEntityContext(scene, grid).Has<DampeningData>();
        foreach (var ship in Assemblies.Ships)
            foreach (var pilot in ship.Members)
            {
                if (!pilot.Flown || !scene.IsEntityAlive(pilot.Entity))
                    continue;
                bool on = new DEntityContext(scene, pilot.Entity).Has<DampeningData>();
                if (!Switches.TryGetValue(pilot.Entity, out bool before) || before == on)
                    continue;
                foreach (var m in pilot.Unit.Members)
                {
                    if (!scene.IsEntityAlive(m.Entity))
                        continue;
                    var grid = new DEntityContext(scene, m.Entity);
                    if (grid.Has<DampeningData>() != on)
                        grid.ToggleDampeners();
                    if (m.Flown)
                        Switches[m.Entity] = on;     // a second pilot's grid didn't switch by itself
                }
            }
    }

    /// <summary>Docks: grids joined by a connector or magnet, both ways. Mounts: base and top of every piston,
    /// rotor and hinge.</summary>
    internal sealed class Links
    {
        public readonly HashSet<(DEntity, DEntity)> Docks = new();
        public readonly List<(DEntity Base, DEntity Top)> Mounts = new();
    }

    public static Links FindLinks(Session server)
    {
        var links = new Links();
        var docks = links.Docks;
        foreach (var block in server.GetEntitiesOfType<ConnectorComponent>())
            Add(block, block.Get<ConnectorComponent>().ConnectedEntity);
        foreach (var block in server.GetEntitiesOfType<MagneticBlockComponent>())
            if (block.Get<MagneticBlockComponent>() is { IsLocked: true } magnet)
                Add(block, magnet.LockedEntity);
        // A magnet holding a parked arm of the same ship isn't a dock.
        foreach (var (bottom, top) in Joints.Find(server))
        {
            links.Mounts.Add((bottom.DEntity, top.DEntity));
            docks.Remove((bottom.DEntity, top.DEntity));
            docks.Remove((top.DEntity, bottom.DEntity));
        }
        return links;

        void Add(Entity block, Entity? other)
        {
            if (other == null || block.TryGet<CubeBlockComponent>()?.Grid is not { } grid)
                return;
            // A connector knows the other connector, a magnet may know the grid itself.
            DEntity a = grid.DEntity, b = other.TryGet<CubeBlockComponent>()?.Grid.DEntity ?? other.DEntity;
            docks.Add((a, b));
            docks.Add((b, a));
        }
    }
}
