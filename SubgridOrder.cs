namespace SE2ConnectedMassFix;

/// <summary>Which grid of a ship is the main one, and where its subgrids go in a list. Plain logic, no game types.</summary>
internal static class SubgridOrder
{
    /// <summary>
    /// For every subgrid, the main grid of its ship. Grids are joined by <paramref name="joints"/> (piston, rotor
    /// or hinge base -> its top). The main grid is the one not mounted on another; if that isn't exactly one,
    /// the one that was main before, then the heaviest.
    /// </summary>
    public static Dictionary<T, T> FindMains<T>(IReadOnlyList<(T Grid, float Mass)> grids, IEnumerable<(T Base, T Top)> joints,
        ISet<T> mainBefore) where T : notnull
    {
        var links = grids.ToDictionary(g => g.Grid, _ => new List<T>());
        var mounted = new HashSet<T>();
        foreach (var (bottom, top) in joints)
        {
            if (bottom.Equals(top) || !links.TryGetValue(bottom, out var fromBase) || !links.TryGetValue(top, out var fromTop))
                continue;
            fromBase.Add(top);
            fromTop.Add(bottom);
            mounted.Add(top);
        }
        var masses = grids.ToDictionary(g => g.Grid, g => g.Mass);
        var mains = new Dictionary<T, T>();
        var seen = new HashSet<T>();
        foreach (var (start, _) in grids)
        {
            if (!seen.Add(start))
                continue;
            var ship = new List<T> { start };
            for (int i = 0; i < ship.Count; i++)      // grows while it runs
                foreach (var next in links[ship[i]])
                    if (seen.Add(next))
                        ship.Add(next);
            if (ship.Count == 1)
                continue;
            var free = ship.Where(g => !mounted.Contains(g)).ToList();
            var main = (free.Count > 0 ? free : ship).OrderByDescending(mainBefore.Contains).ThenByDescending(g => masses[g]).First();
            foreach (var g in ship)
                if (!g.Equals(main))
                    mains[g] = main;
        }
        return mains;
    }

    /// <summary>One top-level grid as listed: its own row first, then the rows inside it.</summary>
    public sealed class Block<TRow>(TRow grid)
    {
        public readonly TRow Grid = grid;
        public readonly List<TRow> Inside = new();
        public Block<TRow>? Main;
        public bool Open;
        public readonly List<Block<TRow>> Subgrids = new();
    }

    /// <summary>The rows with every subgrid moved to right under its main grid's row, or left out while the main
    /// grid is collapsed. The order is otherwise kept. <paramref name="sorted"/>: main grids stay where their own
    /// name puts them; otherwise a ship goes where its first listed grid was (the game lists the grid you opened first).</summary>
    public static List<TRow> Arrange<TRow>(IReadOnlyList<Block<TRow>> blocks, bool sorted)
    {
        foreach (var block in blocks)
            block.Main?.Subgrids.Add(block);
        var rows = new List<TRow>();
        var done = new HashSet<Block<TRow>>();
        foreach (var block in blocks)
        {
            if (sorted && block.Main != null)
                continue;
            var main = block.Main ?? block;
            if (!done.Add(main))
                continue;
            rows.Add(main.Grid);
            if (main.Open)
                foreach (var sub in main.Subgrids)
                {
                    rows.Add(sub.Grid);
                    rows.AddRange(sub.Inside);
                }
            rows.AddRange(main.Inside);
        }
        return rows;
    }
}
