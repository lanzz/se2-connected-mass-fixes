using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Models;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.DCS.Definitions;
using Keen.VRage.DCS.ObjectBuilders;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;

namespace SE2ConnectedMassFix.Game;

/// <summary>What a projected block is, mechanically: a base (piston, rotor, hinge), a top, or neither.</summary>
internal sealed class MechanicalPart
{
    public ToppedMechanicalBlockDefinition? Base;
    public MechanicalTopDefinition? Top;
    /// <summary>The joint's position on the block, in the block's own space.</summary>
    public RelativeTransform Pivot;

    private static readonly Dictionary<EntityCompositeDefinition, MechanicalPart?> Cache = new(ReferenceEqualityComparer.Instance);

    /// <summary>Server thread only (the cache isn't locked).</summary>
    public static MechanicalPart? Of(EntityObjectBuilder block)
    {
        if (Cache.TryGetValue(block.Definition, out var known))
            return known;

        MechanicalPart? part = null;
        var definitions = block.Definition.Definitions;
        var bottom = definitions.OfType<ToppedMechanicalBlockDefinition>().FirstOrDefault();
        var top = definitions.OfType<MechanicalTopDefinition>().FirstOrDefault();
        var model = definitions.OfType<BlockModelComponentDefinition>().FirstOrDefault();
        if (model != null && (top != null || bottom?.TopPrefab != null))
        {
            var dummies = Singleton<DefinitionManager>.Instance.GetConfiguration<MechanicalBlockConfiguration>().PivotDummies;
            Matrix pivot = Matrix.Normalize(MechanicalBlockHelper.GetPivotMatrix(model, dummies));
            part = new MechanicalPart { Base = bottom, Top = top, Pivot = pivot };
        }
        return Cache[block.Definition] = part;
    }

    /// <summary>Where a base expects its top's joint, in the base block's space. Pistons add their extension,
    /// rotors and hinges their height offset.</summary>
    public RelativeTransform TopPivot(EntityObjectBuilder baseBlock)
    {
        float extension = baseBlock.ObjectBuilders.OfType<PistonObjectBuilder>().FirstOrDefault()?.CurrentPosition ?? 0f;
        float height = baseBlock.ObjectBuilders.OfType<HingeObjectBuilder>().FirstOrDefault()?.VerticalOffset ?? 0f;
        return Pivot * new RelativeTransform(Vector3.UnitZ * extension + Vector3.Forward * height);
    }

    /// <summary>False for a base that was saved without a top: it won't make one when welded either.</summary>
    public static bool WantsTop(EntityObjectBuilder baseBlock) =>
        baseBlock.ObjectBuilders.OfType<ToppedMechanicalBlockObjectBuilder>().FirstOrDefault()?.AttachSpawnTopOnSpawn ?? false;
}
