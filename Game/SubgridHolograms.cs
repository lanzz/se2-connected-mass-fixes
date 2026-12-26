using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using Keen.Game2.Simulation;
using Keen.Game2.Simulation.GameSystems.BlockPlacement;
using Keen.Game2.Simulation.GameSystems.BlockPlacement.Projections;
using Keen.Game2.Simulation.GameSystems.GridPrefabs;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.ObjectBuilders;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Serialization;
using SE2Core;

namespace SE2ConnectedMassFix.Game;

/// <summary>
/// In survival the game deletes every grid but the first from what you place. Its own switch for that
/// (GameFeatureConfig.SubgridProjections) is unfinished: a hologram has one parent grid, so blocks of
/// the other grids would be welded into the main grid. Here each subgrid is its own ordinary hologram:
///
///  1. Placing: the subgrids are taken out of the placed bundle and placed as separate holograms.
///     A projected piston/rotor/hinge that has no top gets a hologram of its top, to build on.
///  2. Waiting: a hologram whose top belongs on a projected base follows that base, and can't be
///     welded yet (it would be a loose grid).
///  3. Welding the base makes the game create the real top. The waiting hologram then moves onto the
///     top's grid and is welded like any other.
///
/// Links are found from positions, so nothing extra is saved: they come back by themselves after a load,
/// and without the plugin the holograms are plain vanilla ones. Everything runs on the server thread.
/// </summary>
internal static class SubgridHolograms
{
    private const int CheckEvery = 10;            // ticks
    private const int DefaultTopAfter = 3;        // checks: lets the holograms of one paste all arrive first
    private const int GiveUpAfter = 60;           // checks (10 s) to wait for a welded base's real top
    private const int FreshFor = 5;               // ticks a new hologram can't be welded, see Fresh
    private const double MaxJointGap = 0.25;      // m, a blueprint can be saved with a slightly stretched joint
    private const double MovedBy = 0.002;         // m between checks

    private sealed record Block(ProjectionSourceComponent Projection, EntityObjectBuilder Builder, MechanicalPart Part, Vector3D Joint);

    private sealed class Link
    {
        public required ProjectionSourceComponent BaseProjection, TopProjection;
        public required EntityObjectBuilder Base, Top;
        public RelativeTransform Offset;          // top hologram relative to the base block
        public WorldTransform LastShip;
        public int StillFor;
    }

    private sealed class Welded
    {
        public required Entity Base;
        public required ProjectionSourceComponent TopProjection;
        public required EntityObjectBuilder Top;
        public required Link Link;
        public int Checks;
    }

    private sealed class BaseState { public required ProjectionSourceComponent Projection; public int Checks; public bool HasHadTop; }

    private static readonly ConcurrentQueue<(EntityObjectBuilder Grid, IdentityId Owner)> Extracted = new();
    private static readonly Dictionary<Entity, Link> Links = new();             // by top hologram
    private static readonly List<Welded> WeldedBases = new();
    /// <summary>
    /// New holograms, with the tick they were made. The client gets a copy at the end of the next tick, and
    /// then replays what happened during that tick. A block welded in between would be missing from the copy
    /// and be removed from it again: a wrong block disappears, or the game crashes if it was the last one.
    /// </summary>
    private static readonly ConcurrentDictionary<Entity, int> Fresh = new();
    private static Dictionary<EntityObjectBuilder, BaseState> _bases = new(ReferenceEqualityComparer.Instance);

    private static FieldInfo _attachOffset = null!, _targetGrid = null!;
    private static volatile Session? _session;                                  // server, while the feature applies
    private static volatile ImmutableHashSet<Entity> _waiting = ImmutableHashSet<Entity>.Empty;
    private static volatile ImmutableHashSet<Entity> _riding = ImmutableHashSet<Entity>.Empty;
    private static GridProjectionsSessionComponent _projections = null!;
    private static bool _stockSwitch, _switched;
    private static int _tick;

    public static void Declare(Feature f)
    {
        _attachOffset = f.NeedField(typeof(AttachedToGridComponent), "_transform")!;
        f.Need("attachment offset type", () => _attachOffset.FieldType == typeof(RelativeTransform));
        f.Need("the game's subgrid switch", () => typeof(GameFeatureConfig).GetField("SubgridProjections") is { IsInitOnly: false, IsLiteral: false });

        f.Postfix(typeof(Scene), "Tick", typeof(SubgridHolograms), nameof(TickPostfix));
        f.Postfix(typeof(GameModeSessionComponent), "PrepareForSpawn", typeof(SubgridHolograms), nameof(PrepareForSpawnPostfix));
        f.Postfix(typeof(GridProjectionsSessionComponent), "TryPrepareMaterializationOB", typeof(SubgridHolograms), nameof(PrepareWeldPostfix));

        // Real tops start at the angle of the projected one. The two callers only to compile them again.
        f.Postfix(typeof(ToppedMechanicalBlockComponent), "GetTargetTransform", typeof(SubgridHolograms), nameof(TopTransformPostfix));
        f.Postfix(typeof(ToppedMechanicalBlockComponent), "PerformQuery", typeof(SubgridHolograms), nameof(Recompile));
        f.Postfix(typeof(ToppedMechanicalBlockComponent), "RequestSpawnTop", typeof(SubgridHolograms), nameof(Recompile));

        // A hologram riding along with a moving ship isn't part of that ship's grid.
        var projections = typeof(GridProjectionsSessionComponent);
        f.Postfix(projections, "TryGetParentGrid", typeof(SubgridHolograms), nameof(ParentGridPostfix));
        f.Postfix(projections, "AllProjections", typeof(SubgridHolograms), nameof(AllProjectionsPostfix));
        // Patched only so the runtime compiles them again, in case the shipped code has the small methods
        // above built in. Must stay after them.
        f.Postfix(projections, "TryGetAnyAttachedProjection", typeof(SubgridHolograms), nameof(Recompile));
        f.Postfix(projections, "AnyProjectionsOverlap", typeof(SubgridHolograms), nameof(Recompile));
        f.Postfix(projections, "SnapshotProjectionsForGrid", typeof(SubgridHolograms), nameof(Recompile));
        _targetGrid = f.NeedField(typeof(ProjectionPlacementTarget), "_grid")!;
        f.Postfix(typeof(ProjectionPlacementTarget), ".ctor", typeof(SubgridHolograms), nameof(PlacementTargetPostfix));
    }

    public static void LetSubgridsThrough(bool on)
    {
        if (on == _switched)
            return;
        if (on)
            _stockSwitch = GameFeatureConfig.SubgridProjections;
        GameFeatureConfig.SubgridProjections = on || _stockSwitch;
        _switched = on;
    }

    // ------------------------------------------------------------------ hooks

    /// <summary>Server thread, after the scene's jobs.</summary>
    private static void TickPostfix(Scene __instance)
    {
        var server = Sessions.Server;
        if (server == null || !ReferenceEquals(server.Scene, __instance))
            return;
        // Changes what can be placed for everyone, so single player only.
        if (GameFeatureConfig.MultiplayerEnabled)
        {
            LetSubgridsThrough(false);
            _session = null;
            return;
        }
        if (!ReferenceEquals(server, _session))
            Start(server);
        foreach (var (entity, born) in Fresh)
            if (_tick - born >= FreshFor)
                Fresh.TryRemove(entity, out _);
        // Subgrids just placed are handled in the same tick: on a moving ship, their positions are only
        // right for an instant.
        if (++_tick % CheckEvery != 0 && Extracted.IsEmpty)
            return;
        try { Check(server); }
        catch
        {
            // Don't leave holograms hanging on a ship with an offset if this was the last run. Links that
            // still make sense are found again by the next check.
            Links.Clear();
            foreach (var entity in _riding)
                if (entity.TryGet<ProjectionSourceComponent>() is { } riding && Exists(riding))
                    Detach(riding);
            _riding = ImmutableHashSet<Entity>.Empty;
            throw;
        }
    }

    private static void Start(Session server)
    {
        Extracted.Clear();
        Links.Clear();
        WeldedBases.Clear();
        Fresh.Clear();
        _bases.Clear();
        _waiting = _riding = ImmutableHashSet<Entity>.Empty;
        _projections = server.Get<GridProjectionsSessionComponent>();
        GridProjectionsSessionComponent.ProjectionMaterializedSignal.Subscribe(_projections.Entity, OnWelded);
        LetSubgridsThrough(true);
        _tick = CheckEvery - 1;           // find the links of a loaded world right away
        _session = server;
    }

    /// <summary>Placing in survival: take the subgrids out before the game makes one hologram of it all.</summary>
    private static void PrepareForSpawnPostfix(GameModeSessionComponent __instance, IdentityId owner, IAccessible? entities)
    {
        if (entities is not EntityBundle bundle || bundle.Roots < 2 || _session is not { } server
            || !ReferenceEquals(server.Get<IGameMode>(), __instance) || __instance.IsCreative(owner))
            return;
        var roots = bundle.RootBuilders.ToArray();
        var grids = roots.Where(r => r.Has<CubeGridComponent>()).ToList();
        // Only grids: a new hologram, the first is the main grid. Otherwise the loose blocks are the
        // main part, going onto an existing grid, and every grid is a subgrid.
        foreach (var grid in grids.Skip(grids.Count == roots.Length ? 1 : 0))
        {
            bundle.Remove(grid);
            if (grid.TryGetDirectChilds().Length > 0)
                Extracted.Enqueue((grid, owner));
        }
    }

    /// <summary>A waiting subgrid hologram can't be welded before its base, nor a new one before the client has it.</summary>
    private static void PrepareWeldPostfix(ProjectionSourceComponent projection,
        ref (BuildResultEnum, EntityObjectBuilder, CubeGridComponent?, EntityObjectBuilder) __result)
    {
        if (_waiting.Contains(projection.Entity) || Fresh.ContainsKey(projection.Entity))
            __result = (BuildResultEnum.FailedGameplayRules, null!, null, null!);
    }

    // While a waiting hologram rides along with a moving ship it's attached to it with an offset. The game
    // doesn't expect offsets: it would compare the hologram's cells with the ship's ("obstruction detected")
    // and put new blocks for the ship into it. These run on the client too, so they go by the attachment.

    private static bool IsRiding(ProjectionSourceComponent p) =>
        _session != null && p.Data.TryGet<EntityParentData>(out var parent) && !Near(parent.Offset, RelativeTransform.Identity);

    private static void ParentGridPostfix(ProjectionSourceComponent projection, ref CubeGridComponent? __result)
    {
        if (__result != null && IsRiding(projection))
            __result = null;
    }

    private static void AllProjectionsPostfix(ref IEnumerable<GridProjectionAABBComponent> __result) =>
        __result = __result.Where(p => !IsRiding(p.Source));

    private static void PlacementTargetPostfix(ProjectionPlacementTarget __instance, ProjectionSourceComponent projectionSource)
    {
        if (IsRiding(projectionSource))
            _targetGrid.SetValue(__instance, null);
    }

    private static void Recompile() { }

    private static void OnWelded(Entity _, ProjectionSourceComponent projection, ProjectionSourceComponent.ChildRef child, Entity block) => Hooks.Subgrids.Run(() =>
    {
        if (projection.TryGetOB(child) is not { } builder)
            return;
        var link = Links.Values.FirstOrDefault(l => l.BaseProjection == projection && SamePlace(l.Base, builder));
        if (link == null)
            return;
        Links.Remove(link.TopProjection.Entity);
        WeldedBases.Add(new Welded { Base = block, TopProjection = link.TopProjection, Top = link.Top, Link = link });
    });

    // ------------------------------------------------------------------ the angle of a new top

    /// <summary>
    /// The game makes every new rotor or hinge top at angle zero. If the welded base has a projected top,
    /// turn the new one to the projected angle. Comes while the base is being added, before OnWelded.
    /// </summary>
    private static void TopTransformPostfix(ToppedMechanicalBlockComponent __instance, ref WorldTransform __result)
    {
        if (__instance is not HingeComponent hinge || _session is not { } server || !ReferenceEquals(hinge.Entity.Scene, server.Scene))
            return;
        RelativeTransform? turn = null;
        Hooks.Subgrids.Run(() => turn = TurnOfNewTop(hinge));
        if (turn is { } t)
            __result = __result * (WorldTransform)t;
    }

    private static RelativeTransform? TurnOfNewTop(HingeComponent hinge)
    {
        var link = WeldedBases.Find(w => w.Base == hinge.Entity)?.Link ?? Links.Values.FirstOrDefault(l => IsBase(l, hinge));
        if (link == null || MechanicalPart.Of(link.Base) is not { Base: { } definition } bottom || MechanicalPart.Of(link.Top) is not { } top
            || MechanicalPart.Of(definition.TopPrefab.Get()) is not { } newTop)
            return null;
        var twist = Twist(RelativeTransform.Inverse(bottom.TopPivot(link.Base)) * (link.Offset * (link.Top.GetChildTransform() * top.Pivot)));
        float angle = 2f * MathF.Atan2(twist.Z, twist.W);
        if (link.Base.ObjectBuilders.OfType<HingeObjectBuilder>().FirstOrDefault() is { } saved)
            NewTops.StartAngle(hinge, saved.Angle, angle);
        return newTop.Pivot * new RelativeTransform(Vector3.Zero, twist) * RelativeTransform.Inverse(newTop.Pivot);
    }

    /// <summary>The rotation around the joint's axis (the pivot's Z), without any tilt of a stretched joint.</summary>
    private static Quaternion Twist(RelativeTransform t)
    {
        var q = t.Orientation;
        float length = MathF.Sqrt(q.Z * q.Z + q.W * q.W);
        return length < 0.01f ? Quaternion.Identity : new Quaternion(0f, 0f, q.Z / length, q.W / length);
    }

    /// <summary>On a grid, compare positions on the grid: on a moving ship, world positions may be a tick apart.</summary>
    private static bool IsBase(Link link, HingeComponent hinge)
    {
        if (!Exists(link.BaseProjection) || hinge.Entity.TryGet<CubeBlockComponent>() is not { Grid: { } grid } block
            || !ReferenceEquals(block.Definition, link.Base.Definition<CubeBlockComponent, CubeBlockDefinition>()))
            return false;
        var projected = link.Base.GetChildTransform();
        if (link.BaseProjection.Entity.Get<AttachedToGridComponent>().AttachedGrid is { } ship)
            return ship == grid.Entity && OnRealGrid(link.BaseProjection) && Near((WorldTransform)hinge.Entity.Data.Get<RelativeTransform>(), (WorldTransform)projected);
        return Near(link.BaseProjection.Data.GetWorldTransform() * (WorldTransform)projected, hinge.Entity.Data.GetWorldTransform());
    }

    // ------------------------------------------------------------------ the check

    private static void Check(Session server)
    {
        while (Extracted.TryDequeue(out var subgrid))
            Spawn(server, subgrid.Grid, subgrid.Owner);

        MoveOntoWeldedTops(server);

        var bases = new List<Block>();
        var tops = new List<Block>();
        Collect(bases, tops);
        KeepLinks(server, bases, tops);
        FindLinks(server, bases, tops);
        Follow();
        Publish();
    }

    private static void Collect(List<Block> bases, List<Block> tops)
    {
        foreach (var hologram in _projections.Projections)
        {
            var source = hologram.Source;
            if (source.ProjectionData is not { Roots: 1 } data)
                continue;
            var world = source.Data.GetWorldTransform();
            var blocks = data.RootBuilders[0].TryGetDirectChilds();
            for (int i = 0; i < blocks.Length; i++)
            {
                if (MechanicalPart.Of(blocks[i]) is not { } part)
                    continue;
                WorldTransform at = world * (WorldTransform)blocks[i].GetChildTransform();
                if (part.Base != null && MechanicalPart.WantsTop(blocks[i]))
                    bases.Add(new Block(source, blocks[i], part, (at * (WorldTransform)part.TopPivot(blocks[i])).Position));
                if (part.Top != null)
                    tops.Add(new Block(source, blocks[i], part, (at * (WorldTransform)part.Pivot).Position));
            }
        }
    }

    /// <summary>Drops links whose base or top hologram is gone, and what was only waiting for a deleted base.</summary>
    private static void KeepLinks(Session server, List<Block> bases, List<Block> tops)
    {
        bool again;
        do
        {
            again = false;
            foreach (var link in Links.Values.ToArray())
            {
                if (!Exists(link.TopProjection))
                {
                    Links.Remove(link.TopProjection.Entity);
                    continue;
                }
                bool wholeBaseGone = !Exists(link.BaseProjection);
                // Painting replaces a block's data, so look for the same block at the same place.
                var top = tops.Find(t => t.Projection == link.TopProjection && SamePlace(t.Builder, link.Top));
                var bottom = wholeBaseGone ? null : bases.Find(b => b.Projection == link.BaseProjection && SamePlace(b.Builder, link.Base));
                if (top != null && bottom != null)
                {
                    if (!ReferenceEquals(link.Base, bottom.Builder) && _bases.Remove(link.Base, out var state))
                        _bases[bottom.Builder] = state;
                    link.Base = bottom.Builder;
                    link.Top = top.Builder;
                    continue;
                }
                Links.Remove(link.TopProjection.Entity);
                // Undone or deleted before welding: the subgrid goes with its ship, and an automatic top
                // with its base. A subgrid whose base alone was removed stays as a normal hologram.
                if (wholeBaseGone || (bottom == null && BlockCount(link.TopProjection) <= 1))
                {
                    server.MarkEntityForClose(link.TopProjection.Entity);
                    again = true;
                }
                else
                    Detach(link.TopProjection);
            }
        } while (again);
    }

    private static void FindLinks(Session server, List<Block> bases, List<Block> tops)
    {
        var seen = new Dictionary<EntityObjectBuilder, BaseState>(ReferenceEqualityComparer.Instance);
        foreach (var bottom in bases)
        {
            if (!Exists(bottom.Projection))
                continue;
            // Painting replaces a block's data, so fall back to the same block at the same place.
            var state = _bases.GetValueOrDefault(bottom.Builder)
                        ?? _bases.FirstOrDefault(b => b.Value.Projection == bottom.Projection && SamePlace(b.Key, bottom.Builder)).Value
                        ?? new BaseState { Projection = bottom.Projection };
            seen[bottom.Builder] = state;
            state.Checks++;
            if (Links.Values.Any(l => ReferenceEquals(l.Base, bottom.Builder)))
            {
                state.HasHadTop = true;
                continue;
            }

            var top = tops.Where(t => t.Projection != bottom.Projection && Exists(t.Projection)
                                      && Vector3D.Distance(t.Joint, bottom.Joint) < MaxJointGap
                                      && bottom.Part.Base!.AllowedTopTypes.Contains(t.Part.Top!.Type))
                          .MinBy(t => Vector3D.Distance(t.Joint, bottom.Joint));
            if (top != null)
            {
                state.HasHadTop = true;
                TryLink(bottom, top);
            }
            else if (!state.HasHadTop && state.Checks >= DefaultTopAfter)
            {
                state.HasHadTop = true;   // once: if the player deletes it, it stays deleted
                SpawnDefaultTop(server, bottom);
            }
        }
        _bases = seen;
    }

    private static void TryLink(Block bottom, Block top)
    {
        var hologram = top.Projection.Entity;
        if (Links.ContainsKey(hologram) || WeldedBases.Exists(w => w.TopProjection == top.Projection) || OnRealGrid(top.Projection))
            return;
        // Two grids joined both ways must not wait for each other.
        for (var p = bottom.Projection; p != null; p = Links.GetValueOrDefault(p.Entity)?.BaseProjection)
            if (p == top.Projection)
                return;
        WorldTransform block = bottom.Projection.Data.GetWorldTransform() * (WorldTransform)bottom.Builder.GetChildTransform();
        Links[hologram] = new Link
        {
            BaseProjection = bottom.Projection, Base = bottom.Builder,
            TopProjection = top.Projection, Top = top.Builder,
            Offset = (RelativeTransform)WorldTransform.GetRelativeTransform(top.Projection.Data.GetWorldTransform(), block),
        };
    }

    // ------------------------------------------------------------------ following a moving ship

    private static void Follow()
    {
        foreach (var link in Links.Values)
        {
            var root = link;
            while (Links.TryGetValue(root.BaseProjection.Entity, out var parent))
                root = parent;
            var attachment = link.TopProjection.Entity.Get<AttachedToGridComponent>();
            var ship = OnRealGrid(root.BaseProjection) ? root.BaseProjection.Entity.Get<AttachedToGridComponent>().AttachedGrid : null;
            if (ship == null)
            {
                if (attachment.AttachedGrid != null)
                    Detach(link.TopProjection);
                continue;
            }

            var shipAt = ship.Data.GetWorldTransform();
            bool moving = !Near(shipAt, link.LastShip);
            link.LastShip = shipAt;
            link.StillFor = moving ? 0 : link.StillFor + 1;

            var offset = OffsetOnShip(link);
            bool riding = attachment.AttachedGrid == ship && Near(Offset(attachment), offset);
            if (!riding && (moving || !Near(shipAt * (WorldTransform)offset, link.TopProjection.Data.GetWorldTransform())))
            {
                link.StillFor = 0;
                attachment.SetAttachment(ship.Get<CubeGridComponent>(), offset);
            }
            else if (attachment.AttachedGrid != null && link.StillFor >= 3)
                Detach(link.TopProjection);   // the ship stopped: a free hologram can be built on normally
        }
    }

    private static RelativeTransform OffsetOnShip(Link link)
    {
        var onBase = link.Base.GetChildTransform() * link.Offset;
        return Links.TryGetValue(link.BaseProjection.Entity, out var parent) ? OffsetOnShip(parent) * onBase : onBase;
    }

    // ------------------------------------------------------------------ after the base is welded

    private static void MoveOntoWeldedTops(Session server)
    {
        for (int i = WeldedBases.Count - 1; i >= 0; i--)
        {
            var welded = WeldedBases[i];
            WeldedBases.RemoveAt(i);          // first, so an error below can't repeat the move
            bool gone = !Exists(welded.TopProjection) || welded.Base.Scene == null || !server.Scene.IsEntityAlive(welded.Base.DEntity);
            var top = gone ? null : welded.Base.TryGet<ToppedMechanicalBlockComponent>()?.ConnectedEntity;
            if (top?.TryGet<CubeBlockComponent>()?.Grid is { } grid)
                MoveOnto(server, welded, top, grid);
            else if (!gone && ++welded.Checks < GiveUpAfter)
                WeldedBases.Insert(i, welded);
            else if (Exists(welded.TopProjection))
            {
                Log.Write("A welded piston, rotor or hinge has no top; its subgrid hologram is now a separate one.");
                Detach(welded.TopProjection);
            }
        }
    }

    /// <summary>
    /// Replaces the hologram by one attached to the real top's grid, without the top block. The real grid
    /// starts at its top block, so every block is moved to that grid's coordinates.
    /// </summary>
    private static void MoveOnto(Session server, Welded welded, Entity realTop, CubeGridComponent grid)
    {
        var old = welded.TopProjection;
        var oldBlocks = old.ProjectionData!.RootBuilders[0].TryGetDirectChilds().ToArray();
        int topIndex = Array.FindIndex(oldBlocks, b => SamePlace(b, welded.Top));
        if (topIndex < 0)
        {
            Detach(old);
            return;
        }
        if (oldBlocks.Length == 1)
        {
            server.MarkEntityForClose(old.Entity);
            return;
        }

        var move = realTop.Data.Get<RelativeTransform>() * RelativeTransform.Inverse(oldBlocks[topIndex].GetChildTransform());
        var root = old.ProjectionData.RootBuilders[0].DeepClone();
        var hierarchy = root.OB<HierarchyComponent, HierarchyComponentObjectBuilder>();
        hierarchy.Children.RemoveAt(topIndex);
        foreach (var block in root.TryGetDirectChilds())
            block.GetChildTransform() = Tidy(move * block.GetChildTransform());
        root.GetWorldTransform() = grid.Data.GetWorldTransform();

        var moved = Spawn(server, root, old.Entity.Get<OwnershipComponent>().Owner).Get<ProjectionSourceComponent>();
        _projections.AttachProjection(moved, grid);

        // Subgrids further out were waiting for bases in the old hologram.
        var newBlocks = moved.ProjectionData!.RootBuilders[0].TryGetDirectChilds().ToArray();
        for (int i = 0; i < oldBlocks.Length; i++)
        {
            if (i == topIndex)
                continue;
            var now = newBlocks[i > topIndex ? i - 1 : i];
            if (_bases.Remove(oldBlocks[i], out var state))
            {
                state.Projection = moved;
                _bases[now] = state;
            }
            foreach (var link in Links.Values)
                if (link.BaseProjection == old && SamePlace(link.Base, oldBlocks[i]))
                    (link.BaseProjection, link.Base) = (moved, now);
        }
        server.MarkEntityForClose(old.Entity);
    }

    // ------------------------------------------------------------------ making holograms

    private static Entity Spawn(Session server, EntityObjectBuilder grid, IdentityId owner)
    {
        var bundle = new EntityBundle();
        bundle.Add(grid, null, isRoot: true);
        var hologram = server.Get<IEntitySpawner>().SpawnEntity(_projections.PrepareGridProjection(bundle, owner));
        Fresh[hologram] = _tick;
        return hologram;
    }

    private static void SpawnDefaultTop(Session server, Block bottom)
    {
        var top = bottom.Part.Base!.TopPrefab.Get();
        if (MechanicalPart.Of(top) is not { Top: not null } part)
            return;
        top.OB<CubeBlockComponent, CubeBlockObjectBuilder>().Color = bottom.Builder.OB<CubeBlockComponent, CubeBlockObjectBuilder>().Color;
        top.GetChildTransform() = RelativeTransform.Identity;

        WorldTransform block = bottom.Projection.Data.GetWorldTransform() * (WorldTransform)bottom.Builder.GetChildTransform();
        var grid = server.Get<IGridPrefabProvider>().GridPrefab.Get();
        grid.AddDirectChild(top);
        grid.GetWorldTransform() = block * (WorldTransform)(bottom.Part.TopPivot(bottom.Builder) * RelativeTransform.Inverse(part.Pivot));
        var hologram = Spawn(server, grid, bottom.Projection.Entity.Get<OwnershipComponent>().Owner).Get<ProjectionSourceComponent>();
        var projected = hologram.ProjectionData!.RootBuilders[0].TryGetDirectChilds()[0];
        TryLink(bottom, new Block(hologram, projected, part, bottom.Joint));
    }

    // ------------------------------------------------------------------ helpers

    private static void Publish()
    {
        var waiting = Links.Keys.Concat(WeldedBases.Select(w => w.TopProjection.Entity)).ToImmutableHashSet();
        _riding = waiting.Where(e => e.Get<AttachedToGridComponent>().AttachedGrid != null).ToImmutableHashSet();
        _waiting = waiting;
    }

    private static bool Exists(ProjectionSourceComponent p) =>
        p.Entity.TryGet<GridProjectionAABBComponent>() is { } hologram && _projections.Projections.Contains(hologram);

    private static int BlockCount(ProjectionSourceComponent p) => p.ProjectionData?.RootBuilders[0].TryGetDirectChilds().Length ?? 0;

    private static RelativeTransform Offset(AttachedToGridComponent a) => (RelativeTransform)_attachOffset.GetValue(a)!;

    /// <summary>Part of a real grid (offset zero), as opposed to free or only riding along.</summary>
    private static bool OnRealGrid(ProjectionSourceComponent p) =>
        p.Entity.Get<AttachedToGridComponent>() is { AttachedGrid: not null } a && Near(Offset(a), RelativeTransform.Identity);

    private static void Detach(ProjectionSourceComponent p)
    {
        var attachment = p.Entity.Get<AttachedToGridComponent>();
        if (attachment.AttachedGrid != null)
            attachment.SetAttachment(null, RelativeTransform.Identity);
    }

    private static bool SamePlace(EntityObjectBuilder a, EntityObjectBuilder b) =>
        ReferenceEquals(a, b) || (a.Definition == b.Definition && Vector3.Distance(a.GetChildTransform().Position, b.GetChildTransform().Position) < 0.05f);

    private static bool Near(WorldTransform a, WorldTransform b) =>
        Vector3D.Distance(a.Position, b.Position) < MovedBy && Math.Abs(Quaternion.Dot(a.Orientation, b.Orientation)) > 0.9999995f;

    /// <summary>Takes rounding errors off a block position (block positions are multiples of 1/8 m).</summary>
    private static RelativeTransform Tidy(RelativeTransform t)
    {
        var p = t.Position * 8f;
        var whole = new Vector3(MathF.Round(p.X), MathF.Round(p.Y), MathF.Round(p.Z));
        if (Vector3.Distance(p, whole) < 0.1f)
            t.Position = whole / 8f;
        t.Orientation = Quaternion.Normalize(t.Orientation);
        return t;
    }
}
