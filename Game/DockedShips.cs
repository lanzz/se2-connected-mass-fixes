using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.CoreData;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Utils;

namespace SE2ConnectedMassFix.Game;

/// <summary>
/// Every docked ship runs its own dampeners, so when one is flown the others brake against it. Here the
/// ships docked to a flown one stay out of it until nobody flies. Every flown ship keeps its dampeners;
/// with several pilots there is no order of priority. Server thread, while the ships are rebuilt.
/// </summary>
internal static class DockedShips
{
    private static readonly StringId PassengerSeat = StringId.Get("PassengerSeat");

    /// <summary>Grids with someone in a cockpit (passenger seats have a CockpitComponent too).</summary>
    public static HashSet<DEntity> FindFlown(Session server)
    {
        var flown = new HashSet<DEntity>();
        foreach (var cockpit in server.GetEntitiesOfType<CockpitComponent>())
            if (cockpit.TryGet<SeatComponent>() is { HasPilot: true } seat && seat.SeatType.Id != PassengerSeat
                && cockpit.TryGet<CubeBlockComponent>()?.Grid is { } grid)
                flown.Add(grid.DEntity);
        return flown;
    }

    public static void Quiet(Session server, Assembly ship, List<(DEntity A, DEntity B)> joints, HashSet<DEntity> flown)
    {
        // The flown ships with all their own subgrids: everything reachable without crossing a dock.
        var own = new HashSet<DEntity>();
        foreach (var m in ship.Members)
            if (flown.Contains(m.Entity))
                own.Add(m.Entity);
        if (own.Count == 0)
            return;
        foreach (var grid in own)
            ship.PilotDampens |= new DEntityContext(server.Scene, grid).Has<DampeningData>();
        var docks = FindDocks(server);
        if (docks.Count == 0)
            return;
        bool grew;
        do
        {
            grew = false;
            foreach (var (a, b) in joints)     // holds both directions
                if (own.Contains(a) && !docks.Contains((a, b)) && own.Add(b))
                    grew = true;
        } while (grew);

        // Only hand over to the flown ship what it can do: with no thrusters there, nobody would brake.
        float capacity = 0f, pushing = 0f, torque = 0f;
        foreach (var m in ship.Members)
        {
            if (!own.Contains(m.Entity))
                continue;
            torque += m.Torque;
            capacity += m.LiftCapacity;
            if (!m.Carried)
                pushing += m.Mass;
        }
        foreach (var m in ship.Members)
        {
            bool docked = !own.Contains(m.Entity);
            m.QuietGyros = docked && torque > 0f;
            if (capacity <= 0f)
                continue;
            m.QuietThrust = docked;
            m.DampMass = docked ? 0f : (ship.TotalMass - pushing) * m.LiftCapacity / capacity;
        }
    }

    private static HashSet<(DEntity, DEntity)> FindDocks(Session server)
    {
        var docks = new HashSet<(DEntity, DEntity)>();
        foreach (var block in server.GetEntitiesOfType<ConnectorComponent>())
            Add(block, block.Get<ConnectorComponent>().ConnectedEntity);
        foreach (var block in server.GetEntitiesOfType<MagneticBlockComponent>())
            if (block.Get<MagneticBlockComponent>() is { IsLocked: true } magnet)
                Add(block, magnet.LockedEntity);
        // A magnet holding a parked arm of the same ship isn't a dock.
        foreach (var block in server.GetEntitiesOfType<PistonComponent>())
            Remove(block, block.Get<PistonComponent>().ConnectedEntity);
        foreach (var block in server.GetEntitiesOfType<HingeComponent>())
            Remove(block, block.Get<HingeComponent>().ConnectedEntity);
        return docks;

        void Remove(Entity block, Entity? top)
        {
            if (top?.TryGet<CubeBlockComponent>()?.Grid is not { } other || block.TryGet<CubeBlockComponent>()?.Grid is not { } grid)
                return;
            docks.Remove((grid.DEntity, other.DEntity));
            docks.Remove((other.DEntity, grid.DEntity));
        }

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
