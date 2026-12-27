using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;

namespace SE2ConnectedMassFix.Game;

internal static class Joints
{
    /// <summary>The grids joined by each piston, rotor and hinge: the one with the base, and the one with the top.
    /// Server thread.</summary>
    public static List<(CubeGridComponent Base, CubeGridComponent Top)> Find(Session server)
    {
        var joints = new List<(CubeGridComponent, CubeGridComponent)>();
        foreach (var block in server.GetEntitiesOfType<PistonComponent>())
            Add(block, block.Get<PistonComponent>().ConnectedEntity);
        foreach (var block in server.GetEntitiesOfType<HingeComponent>())      // rotors too
            Add(block, block.Get<HingeComponent>().ConnectedEntity);
        return joints;

        void Add(Entity block, Entity? top)
        {
            if (top?.TryGet<CubeBlockComponent>()?.Grid is { } topGrid && block.TryGet<CubeBlockComponent>()?.Grid is { } grid)
                joints.Add((grid, topGrid));
        }
    }
}
