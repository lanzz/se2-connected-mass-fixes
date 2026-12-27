using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Keen.Game2.Client.UI.Library.Controls.CustomControls.AdvancedTreeView;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Controls;
using Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Multiplayer.SecureIds;
using SE2Core;

namespace SE2ConnectedMassFix.Game;

/// <summary>
/// The Control Panel lists every grid of a ship at the top level. This lists subgrids under the ship's main
/// grid, with their own icon and colour. Docked ships stay at the top level.
///
/// Only the rows on screen change. The game's list of grids (Tree.TreeNodes) stays flat, so selection, search,
/// groups and other plugins that read it keep working; the tree control's row order and indentation are
/// adjusted each time it builds its rows.
///
/// Server thread: which grid is whose subgrid. UI thread: everything else.
/// </summary>
internal static class SubgridList
{
    private const string RowClass = "Subgrid", IconName = "SE2ConnectedMassFix_SubgridIcon";
    private static readonly IBrush Tint = new ImmutableSolidColorBrush(Color.FromRgb(0xF2, 0xB8, 0x5C));

    private static PropertyInfo _serverGrid = null!;
    private static MethodInfo _refresh = null!, _bindContent = null!;

    // Server thread, under the lock: the lists the game has open. Weak: the game drops them on closing.
    private static readonly List<WeakReference<ControlPanelListModel>> Lists = new();
    /// <summary>Subgrid -> main grid, by the ids the list uses. Replaced as a whole, never changed.</summary>
    private static volatile Dictionary<EntityId, EntityId> _mains = new();
    private static volatile WeakReference<AdvancedTreeView>? _tree;
    private static int _tick;

    public static void Declare(Feature f)
    {
        var server = typeof(StreamedControlPanelSessionComponent);
        var tree = typeof(AdvancedTreeView);
        _serverGrid = f.NeedProperty("Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.ControlPanelGridModelServer", "Grid")!;
        _refresh = (MethodInfo)f.NeedMethod(tree, "RefreshNodes")!;
        _bindContent = (MethodInfo)f.NeedMethod(tree, "TryBindNodeContent")!;
        f.Prefix(typeof(Scene), "Tick", typeof(SubgridList), nameof(TickPrefix));
        f.Postfix(server, "GetOrCreateGridModel", typeof(SubgridList), nameof(GridListedPostfix));
        f.Postfix(tree, "GetItems", typeof(SubgridList), nameof(GetItemsPostfix));
        f.Postfix(tree, "ContainerForItemPreparedOverride", typeof(SubgridList), nameof(RowPreparedPostfix));
        f.Postfix(typeof(ControlPanelItemEntry), "OnApplyTemplate", typeof(SubgridList), nameof(EntryTemplatePostfix));
        f.Postfix(typeof(ControlPanelGridWrapper), "GetRevealPathToEntity", typeof(SubgridList), nameof(RevealEntityPostfix));
        f.Postfix(typeof(ControlPanelGridWrapper), "TryGetRevealPathToGroup", typeof(SubgridList), nameof(RevealGroupPostfix));
        // Only to compile the callers again, in case the shipped code has the methods above built in.
        f.Postfix(server, "AddRootEntity", typeof(SubgridList), nameof(Recompile));
        f.Postfix(tree, "RefreshNodes", typeof(SubgridList), nameof(Recompile));
        f.Postfix(tree, "OnKeyDown", typeof(SubgridList), nameof(Recompile));
    }

    private static void Recompile() { }

    // ---------------------------------------------------------------- which grid is whose subgrid

    /// <summary>Right when the game lists a grid, so the list is in order the first time it's shown.</summary>
    private static void GridListedPostfix(ControlPanelListModel model)
    {
        lock (Lists)
            if (!Lists.Any(l => l.TryGetTarget(out var known) && ReferenceEquals(known, model)))
                Lists.Add(new WeakReference<ControlPanelListModel>(model));
        if (Sessions.Server is { } server && server.Scene.IsCurrentThreadDCS())
            Update(server);
    }

    /// <summary>Server thread, once a second: joints made or broken while the list is open.</summary>
    private static void TickPrefix(Scene __instance)
    {
        if (Sessions.Server is { } server && ReferenceEquals(server.Scene, __instance) && ++_tick % 60 == 0)
            Update(server);
    }

    private static void Update(Session server)
    {
        lock (Lists)
        {
            Lists.RemoveAll(l => !l.TryGetTarget(out _));
            if (Lists.Count == 0)
            {
                _mains = new();
                return;
            }
            var joints = Joints.Find(server);
            var before = _mains;
            var mainBefore = before.Values.ToHashSet();
            var mains = new Dictionary<EntityId, EntityId>();
            foreach (var list in Lists)
            {
                if (!list.TryGetTarget(out var model))
                    continue;
                var ids = new Dictionary<Entity, EntityId>();
                var grids = new List<(EntityId, float)>();
                foreach (var grid in model.Grids)
                    if (_serverGrid.DeclaringType!.IsInstanceOfType(grid) && _serverGrid.GetValue(grid) is CubeGridComponent { Entity: { } entity }
                        && ids.TryAdd(entity, grid.EntityId))
                        grids.Add((grid.EntityId, grid.Mass));
                var own = joints.Where(j => ids.ContainsKey(j.Base.Entity) && ids.ContainsKey(j.Top.Entity)).Select(j => (ids[j.Base.Entity], ids[j.Top.Entity]));
                foreach (var (sub, main) in SubgridOrder.FindMains(grids, own, mainBefore))
                    mains[sub] = main;
            }
            if (mains.Count == before.Count && mains.All(m => before.TryGetValue(m.Key, out var main) && main.Equals(m.Value)))
                return;
            _mains = mains;
        }
        if (_tree != null)
            Dispatcher.UIThread.Post(() => Hooks.List.Run(Redraw));
    }

    // ---------------------------------------------------------------- rows

    private static void Redraw()
    {
        if (_tree?.TryGetTarget(out var tree) == true && tree.IsAttachedToVisualTree())
            _refresh.Invoke(tree, null);
    }

    /// <summary>The game also uses this control for other lists, such as GPS points.</summary>
    private static IEnumerable<ControlPanelGridWrapper>? GridsOf(AdvancedTreeView tree) =>
        tree.ItemsSource as IEnumerable<ControlPanelGridWrapper>;

    private static void GetItemsPostfix(AdvancedTreeView __instance, bool includeHiddenItems, ref IEnumerable<object> __result)
    {
        var tree = __instance;
        if (GridsOf(tree) == null)
            return;
        if (_tree?.TryGetTarget(out var known) != true || !ReferenceEquals(known, tree))
        {
            _tree = new WeakReference<AdvancedTreeView>(tree);
            AddRowStyle(tree);
        }
        var mains = _mains;
        if (mains.Count == 0)
            return;

        var rows = __result.ToList();      // the game's code runs once, here
        __result = rows;
        var blocks = new List<SubgridOrder.Block<object>>();
        var byId = new Dictionary<EntityId, SubgridOrder.Block<object>>();
        foreach (var row in rows)
        {
            if (row is ControlPanelGridWrapper grid)
            {
                var block = new SubgridOrder.Block<object>(grid);
                blocks.Add(block);
                byId.TryAdd(grid.Model.EntityId, block);
            }
            else if (blocks.Count > 0)
                blocks[^1].Inside.Add(row);
            else
                return;      // not the list this was written for
        }
        foreach (var block in blocks)
        {
            if (!mains.TryGetValue(((ControlPanelGridWrapper)block.Grid).Model.EntityId, out var id) || !byId.TryGetValue(id, out var main)
                || tree.TryGetNode(main.Grid) is not { } mainNode || tree.TryGetNode(block.Grid) is not { } node)
                continue;
            // The tree follows changes inside a grid only once it has been expanded, but whether the main grid
            // has anything to show matters here even when it's collapsed.
            if (mainNode.Content == null)
                _bindContent.Invoke(tree, new object[] { mainNode });
            // The game hides a grid's row when nothing in it matches the search. Its subgrids then stay at the top.
            if (!((ControlPanelGridWrapper)main.Grid).HasAnyVisibleChild)
                continue;
            block.Main = main;
            main.Open = mainNode.Expanded || includeHiddenItems;
            node.Parent = mainNode;      // indentation; the game resets it before each rebuild
        }
        __result = SubgridOrder.Arrange(blocks, tree.Comparer != null);
    }

    // ---------------------------------------------------------------- jumping to a block or group

    private static ControlPanelGridWrapper? MainOf(ControlPanelGridWrapper grid) =>
        _mains.TryGetValue(grid.Model.EntityId, out var main) && _tree?.TryGetTarget(out var tree) == true
            ? GridsOf(tree)?.FirstOrDefault(g => g.Model.EntityId.Equals(main)) : null;

    /// <summary>The path lists what to expand, outermost first: the main grid comes before its subgrid.</summary>
    private static void RevealEntityPostfix(ControlPanelGridWrapper __instance, List<ITreeItem> path)
    {
        if (MainOf(__instance) is { } main && !path.Contains(main))
            path.Insert(0, main);
    }

    private static void RevealGroupPostfix(ControlPanelGridWrapper __instance, List<ITreeItem> path, ControlPanelGroupWrapper? __result)
    {
        if (__result != null)
            RevealEntityPostfix(__instance, path);
    }

    // ---------------------------------------------------------------- icon and colour

    private static void RowPreparedPostfix(Control container, object? item)
    {
        if (item is ControlPanelGridWrapper && container.FindDescendantOfType<ControlPanelItemEntry>() is { } entry)
            Mark(entry, item);
    }

    private static void EntryTemplatePostfix(ControlPanelItemEntry __instance) => Mark(__instance, __instance.DataContext);

    private static void Mark(ControlPanelItemEntry entry, object? item)
    {
        bool subgrid = item is ControlPanelGridWrapper grid && _mains.ContainsKey(grid.Model.EntityId);
        entry.Classes.Set(RowClass, subgrid);
        // The scroll area around the name hasn't built its own contents yet on a new row, so ask it directly.
        var area = entry.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "PART_DoubleClickArea");
        if (area?.Parent is not Grid row || area.Child is not ScrollViewer { Content: TextBox name })
            return;      // no template yet: called again when it has one
        var icon = row.Children.FirstOrDefault(c => c.Name == IconName);
        if (subgrid == (icon != null))
            return;
        if (icon != null)
            row.Children.Remove(icon);
        else
            row.Children.Add(MakeIcon(name));
        area.Margin = new Thickness(subgrid ? 26 : 0, 0, 0, 0);
    }

    /// <summary>A small hinge: a ring with an arm to the left, and a solid disc inside it with an arm up to the
    /// right, 135 degrees apart. The ring is open where the disc's arm passes. Always in the colour of the row's text.</summary>
    private static Control MakeIcon(TextBox name)
    {
        var icon = new Canvas
        {
            Name = IconName, Width = 16, Height = 16, Margin = new Thickness(4, 0, 0, 0), IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
        };
        var colour = name.GetObservable(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty).ToBinding();
        var lines = new Avalonia.Controls.Shapes.Path
        {
            Data = new PathGeometry
            {
                Figures = new PathFigures
                {
                    Line(new Point(8.88, 5.34), new ArcSegment
                    {
                        Point = new Point(12.16, 8.62), Size = new Size(4.25, 4.25), IsLargeArc = true, SweepDirection = SweepDirection.CounterClockwise,
                    }),
                    Line(new Point(0, 9.5), new LineSegment { Point = new Point(3.75, 9.5) }),
                    Line(new Point(8, 9.5), new LineSegment { Point = new Point(14.6, 2.9) }),
                },
            },
            StrokeThickness = 1.5,
        };
        lines.Bind(Shape.StrokeProperty, colour);
        icon.Children.Add(lines);
        var disc = new Ellipse { Width = 4, Height = 4 };
        Canvas.SetLeft(disc, 6);
        Canvas.SetTop(disc, 7.5);
        disc.Bind(Shape.FillProperty, colour);
        icon.Children.Add(disc);
        return icon;

        static PathFigure Line(Point start, PathSegment segment) =>
            new() { StartPoint = start, IsClosed = false, IsFilled = false, Segments = new PathSegments { segment } };
    }

    /// <summary>Not while selected or under the mouse: the row's background is bright then, and the game
    /// changes the text colour to match.</summary>
    private static void AddRowStyle(AdvancedTreeView tree)
    {
        if (tree.Styles.OfType<Style>().Any(s => s.Resources.ContainsKey(RowClass)))
            return;
        var style = new Style(x => x.OfType<AdvancedTreeViewItem>().Not(y => y.Class(":selected")).Not(y => y.Class(":pointerover"))
            .Descendant().OfType<ControlPanelItemEntry>().Class(RowClass).Descendant().OfType<TextBox>());
        style.Setters.Add(new Setter(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, Tint));
        style.Resources[RowClass] = true;
        tree.Styles.Add(style);
    }
}
