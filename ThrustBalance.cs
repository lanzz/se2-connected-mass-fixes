using Keen.VRage.Library.Mathematics;

namespace SE2ConnectedMassFix;

/// <summary>
/// Finds how hard each thruster group must push so that together they push a ship exactly one way.
/// Grids joined at an angle, with different thrust in each direction, would otherwise push it sideways too.
/// Plain math, no game state. Not thread safe: one instance per thread.
///
/// It is a small linear program: the most force along the wanted direction, with everything sideways cancelling
/// out and no thruster over its limit. Every step of the search is itself balanced, so stopping early is safe.
/// That finds how strong a push can be. Often many ways of firing give that same push, and the search ends at a
/// lopsided one, so SpreadEvenly then splits the push again so that matching thrusters fire alike.
/// </summary>
internal sealed class ThrustBalance
{
    /// <summary>What a newton of thrust must bring at least, in newtons along the wanted direction. Keeps
    /// thrusters that point almost sideways from burning fuel just to cancel each other out.</summary>
    private const double Effort = 0.1;
    /// <summary>What a newton of sideways push costs, where it can't be avoided. See Solve.</summary>
    private const double Skew = 1.05;
    /// <summary>Closer to a ship axis than this (about 3 degrees) counts as on it: joints are never exact.</summary>
    private const float Snap = 0.05f;
    /// <summary>Most of the strongest push that is used when thrusters are at an angle. The last percent would again
    /// depend on tiny differences between the joints' angles, and fire one side more than the other.</summary>
    private const float Evenly = 0.99f;
    /// <summary>How sharply a thruster's power may depend on its angle: 2 means at most 3.5% of power per degree. The
    /// strongest push can need far more than that, and then of two thrusters a few degrees apart one fires fully and
    /// the other hardly at all. A slightly weaker push that uses both alike is better.</summary>
    private const double Sharpest = 2;
    /// <summary>What may be given up for that, as a part of the strongest push.</summary>
    private const float Weakest = 0.75f;

    private readonly List<(Vector3 Direction, float Limit)> _thrusters = new();
    private readonly List<float> _used = new(), _normal = new();
    private bool _straight = true;      // all thrusters are along the axes
    private bool _even;                 // the last push found already fires matching thrusters alike
    private float[] _held = new float[32];
    private float _share;               // of the strongest push, used by the last one
    private double _sharpness;          // of the split SpreadEvenly found last
    private double[] _found = new double[32], _x = new double[32], _best = new double[32], _limit = new double[32];
    private double[] _cost = new double[32], _ax = new double[32], _ay = new double[32], _az = new double[32];
    private bool[] _basic = new bool[32], _upper = new bool[32];

    public void Clear()
    {
        _thrusters.Clear();
        _used.Clear();
        _normal.Clear();
        _straight = true;
    }

    /// <summary>Adds the thrusters of one grid: its axes, and how hard it can push along and against each right now.
    /// normalPositive/normalNegative is what counts as full power. The game lets thrusters brake at several times that,
    /// and power is shared by normal thrust, so that a grid that may brake doesn't do most of the work.</summary>
    public void AddGrid(Vector3 x, Vector3 y, Vector3 z, Vector3 positive, Vector3 negative, Vector3 normalPositive, Vector3 normalNegative)
    {
        (x, y, z) = (OnAxis(x), OnAxis(y), OnAxis(z));
        Add(x, positive.X, normalPositive.X); Add(y, positive.Y, normalPositive.Y); Add(z, positive.Z, normalPositive.Z);
        Add(-x, negative.X, normalNegative.X); Add(-y, negative.Y, normalNegative.Y); Add(-z, negative.Z, normalNegative.Z);
    }

    /// <summary>The direction, moved onto the nearest axis if it's almost there.</summary>
    public static Vector3 OnAxis(Vector3 direction)
    {
        Vector3 d = new(Clean(direction.X), Clean(direction.Y), Clean(direction.Z));
        return d / d.Length();

        static float Clean(float v) => MathF.Abs(v) < Snap ? 0f : v;
    }

    private void Add(Vector3 direction, float limit, float normal)
    {
        _thrusters.Add((direction, limit > 0f && float.IsFinite(limit) ? limit : 0f));
        _used.Add(0f);
        _normal.Add(normal > 0f && float.IsFinite(normal) ? normal : 0f);
        _straight &= MathF.Max(MathF.Abs(direction.X), MathF.Max(MathF.Abs(direction.Y), MathF.Abs(direction.Z))) > 0.9999f;
    }

    /// <summary>Force a grid gives in all pushes so far, along its own axes.</summary>
    public Vector3 Used(int grid)
    {
        int k = grid * 6;
        return new Vector3(_used[k] - _used[k + 3], _used[k + 1] - _used[k + 4], _used[k + 2] - _used[k + 5]);
    }

    /// <summary>Spends thrust on this force, or as much of it as there is in that direction. Returns the force really
    /// given. What it used is gone for the next push, except that pushing back can take it off again.</summary>
    public Vector3 Push(Vector3 force) => Push(force, Evenly);

    private Vector3 Push(Vector3 force, float most)
    {
        float strength = force.Length();
        float possible = strength > 0f ? Solve(force / strength) : 0f;
        if (!(possible > 0f))
            return Vector3.Zero;
        float part = MathF.Min(1f, strength / possible);
        if (!_even)
            part = _straight || most >= 1f ? SpreadEvenly(part) : SpreadGently(MathF.Min(part, most));
        Vector3 given = Vector3.Zero;
        for (int i = 0; i < _thrusters.Count; i++)
        {
            float f = (float)_best[i] * part;
            if (f <= 0f)
                continue;
            given += _thrusters[i].Direction * f;
            _used[i] += f;
            int back = i % 6 < 3 ? i + 3 : i - 3;
            _thrusters[i] = (_thrusters[i].Direction, MathF.Max(0f, _thrusters[i].Limit - f));
            _thrusters[back] = (_thrusters[back].Direction, _thrusters[back].Limit + f);
        }
        _share = MathF.Min(1f, given.Length() / possible);
        return given;
    }

    /// <summary>SpreadEvenly, but with less push where only that keeps matching thrusters alike. Never below Weakest;
    /// there it takes the split as it is, so that power doesn't jump while the ship or its joints move.</summary>
    private float SpreadGently(float part)
    {
        int n = _thrusters.Count;
        Array.Copy(_best, _found, n);
        return Gentlest(MathF.Min(part, Weakest), part, p =>
        {
            Array.Copy(_found, _best, n);
            return SpreadEvenly(p);
        });
    }

    /// <summary>Uses the most push between these two that isn't too sharp. Spread tries one and leaves its split in
    /// _best.</summary>
    private float Gentlest(float least, float most, Func<float, float> spread)
    {
        float result = spread(most);
        if (_sharpness <= Sharpest || least >= most)
            return result;
        result = spread(least);
        if (_sharpness == double.MaxValue)      // at the edge of what the ship can do: weakening doesn't help
            return spread(most);
        if (_sharpness > Sharpest)
            return result;
        float good = least, bad = most;
        for (int i = 0; i < 8; i++)
        {
            float middle = (good + bad) / 2;
            spread(middle);
            if (_sharpness <= Sharpest)
                good = middle;
            else
                bad = middle;
        }
        return spread(good);
    }

    /// <summary>
    /// Changes _best to the most even way of giving the same push, and returns the part of it to use. Each thruster
    /// fires at (its direction · aim) of its normal power, between 0 and its limit: the better it points, the harder
    /// it fires. The one aim that gives the wanted push is found with Newton's method. There is only one such split,
    /// so thrusters that point the same way, or mirror each other on a symmetrical ship, fire alike.
    /// </summary>
    private float SpreadEvenly(float part)
    {
        int n = _thrusters.Count;
        _sharpness = double.MaxValue;
        double wx = 0, wy = 0, wz = 0, sum = 0;
        for (int i = 0; i < n; i++)
        {
            var d = _thrusters[i].Direction;
            wx += d.X * _best[i]; wy += d.Y * _best[i]; wz += d.Z * _best[i];
            sum += Normal(i);
        }
        if (!(sum > 0))
            return part;
        double use = part / sum;
        (wx, wy, wz) = (wx * use, wy * use, wz * use);
        double good = 1e-6 * Math.Sqrt(wx * wx + wy * wy + wz * wz);

        double ax = 0, ay = 0, az = 0;
        double value = Try(0, 0, 0, out var slope, out _);
        for (int step = 0; step < 60; step++)
        {
            if (Math.Sqrt(slope.X * slope.X + slope.Y * slope.Y + slope.Z * slope.Z) <= good)
            {
                for (int i = 0; i < n; i++)
                    _best[i] = Fire(i, ax, ay, az);
                _sharpness = Math.Sqrt(ax * ax + ay * ay + az * az);
                return 1f;
            }
            Try(ax, ay, az, out _, out var m);
            // A little extra on the diagonal, for directions in which nothing fires (yet).
            double extra = 1e-9 + 1e-3 * Math.Sqrt(good + Math.Abs(slope.X) + Math.Abs(slope.Y) + Math.Abs(slope.Z)) * (m.XX + m.YY + m.ZZ);
            double xx = m.XX + extra, yy = m.YY + extra, zz = m.ZZ + extra;
            double cx = yy * zz - m.YZ * m.YZ, cy = m.XZ * m.YZ - m.XY * zz, cz = m.XY * m.YZ - m.XZ * yy;
            double det = xx * cx + m.XY * cy + m.XZ * cz;
            double dx = -(cx * slope.X + cy * slope.Y + cz * slope.Z) / det;
            double dy = -(cy * slope.X + (xx * zz - m.XZ * m.XZ) * slope.Y + (m.XY * m.XZ - xx * m.YZ) * slope.Z) / det;
            double dz = -(cz * slope.X + (m.XY * m.XZ - xx * m.YZ) * slope.Y + (xx * yy - m.XY * m.XY) * slope.Z) / det;
            double down = dx * slope.X + dy * slope.Y + dz * slope.Z;
            bool moved = false;
            for (double t = 1; t > 1e-7 && down < 0; t /= 2)
            {
                double next = Try(ax + t * dx, ay + t * dy, az + t * dz, out var nextSlope, out _);
                if (!(next <= value + 1e-4 * t * down))
                    continue;
                (ax, ay, az, value, slope, moved) = (ax + t * dx, ay + t * dy, az + t * dz, next, nextSlope, true);
                break;
            }
            if (!moved)
                break;
        }
        // Not found: this push is at the very edge of what the ship can do. Then only make thrusters that point
        // the same way fire alike, which doesn't change the push.
        for (int i = 0; i < n; i++)
        {
            double fired = 0, most = 0;
            for (int j = 0; j < n; j++)
                if (_thrusters[i].Direction.Dot(_thrusters[j].Direction) > 0.9999f)
                {
                    fired += _best[j];
                    most += _thrusters[j].Limit;
                }
            _x[i] = most > 0 ? _thrusters[i].Limit * (fired / most) : 0;
        }
        Array.Copy(_x, _best, n);
        return part;

        double Fire(int i, double x, double y, double z)
        {
            Vector3 d = _thrusters[i].Direction;
            return Math.Clamp((d.X * x + d.Y * y + d.Z * z) * Normal(i), 0, _thrusters[i].Limit);
        }

        // The function whose lowest point is the wanted aim. Its slope is the push at this aim, less the wanted one.
        double Try(double x, double y, double z, out (double X, double Y, double Z) s,
            out (double XX, double YY, double ZZ, double XY, double XZ, double YZ) curve)
        {
            double total = -(wx * x + wy * y + wz * z);
            s = (-wx, -wy, -wz);
            curve = default;
            for (int i = 0; i < n; i++)
            {
                var (d, l) = _thrusters[i];
                double along = d.X * x + d.Y * y + d.Z * z, normal = Normal(i) / sum;
                if (along < 0 || normal <= 0 || l <= 0)
                    continue;
                double most = l / sum / normal, fire = Math.Min(along, most);
                total += normal * fire * (along - fire / 2);
                double force = normal * fire;
                s.X += force * d.X; s.Y += force * d.Y; s.Z += force * d.Z;
                if (along >= most)
                    continue;
                curve.XX += normal * d.X * d.X; curve.YY += normal * d.Y * d.Y; curve.ZZ += normal * d.Z * d.Z;
                curve.XY += normal * d.X * d.Y; curve.XZ += normal * d.X * d.Z; curve.YZ += normal * d.Y * d.Z;
            }
            return total;
        }
    }

    /// <summary>Call between holding the ship up and pushing it: Settle keeps what was used until here.</summary>
    public void Hold()
    {
        if (_held.Length < _used.Count)
            _held = new float[_used.Count * 2];
        _used.CopyTo(_held);
        _share = 0f;
    }

    /// <summary>
    /// After the push: splits it together with the hold over the thrusters once more. Each was split without knowing
    /// of the other, so while braking, a thruster that holds the ship up but also pushes it forward would keep
    /// working against the brakes. The hold stays as it is; the push may get weaker for an even split, as in Push.
    /// </summary>
    public void Settle()
    {
        int n = _thrusters.Count;
        MakeRoom(n);
        bool any = false;
        for (int i = 0; i < n; i += 6)
            for (int k = i; k < i + 3; k++)
            {
                // Back to the limits from before the hold. Of two opposite thrusters only the difference counts.
                float net = _used[k] - _used[k + 3];
                any |= net != 0f;
                _thrusters[k] = (_thrusters[k].Direction, MathF.Max(0f, _thrusters[k].Limit + net));
                _thrusters[k + 3] = (_thrusters[k + 3].Direction, MathF.Max(0f, _thrusters[k + 3].Limit - net));
            }
        if (!any)
            return;
        // Not when the hold alone already needs a sharp split: then a weaker push wouldn't change that.
        Spread(0f);
        float least = _sharpness > Sharpest || _share <= Weakest ? 1f : Weakest / _share;
        float part = Gentlest(least, 1f, Spread);
        for (int i = 0; i < n; i++)
            _used[i] = (float)_best[i] * part;

        float Spread(float push)
        {
            for (int i = 0; i < n; i++)
            {
                int back = i % 6 < 3 ? i + 3 : i - 3;
                float held = _held[i] - _held[back], all = _used[i] - _used[back];
                _best[i] = MathF.Max(0f, held + (all - held) * push);
            }
            return SpreadEvenly(1f);
        }
    }

    /// <summary>Like Push, but where thrust runs short on one of these axes, still gives all it can on the others:
    /// for holding up a tilted ship, most of the lift is better than a small but exactly upright one.</summary>
    public Vector3 PushByAxis(Vector3 force, Vector3 x, Vector3 y, Vector3 z)
    {
        Vector3 given = Vector3.Zero;
        float least = force.Length() * 1e-4f;
        for (int pass = 0; pass < 3; pass++)
        {
            Vector3 missing = force - given;
            Vector3 next = Part(missing, x) + Part(missing, y) + Part(missing, z);
            if (!(next.Length() > least))
                break;
            given += Push(next, 1f);      // a ship that can only just hover needs all of it
        }
        return given;

        Vector3 Part(Vector3 of, Vector3 axis)
        {
            float wanted = of.Dot(axis);
            return MathF.Abs(wanted) <= least ? Vector3.Zero
                : axis * MathF.CopySign(MathF.Min(MathF.Abs(wanted), Solve(axis * MathF.Sign(wanted))), wanted);
        }
    }

    /// <summary>
    /// The strongest push along <paramref name="direction"/> (unit vector); returns its force. If the thrusters
    /// can't make a straight push worth having (nothing there to cancel the sideways part), it allows some
    /// sideways push rather than leaving the ship unable to move.
    /// </summary>
    public float Solve(Vector3 direction)
    {
        if (_straight && Simple(direction, out float force))
        {
            _even = AllNormal();
            return force;
        }
        _even = false;
        double loose = Run(direction, true);
        double straight = Run(direction, false);      // _best is from the last one run
        return (float)(straight < 0.2 * loose ? Run(direction, true) : straight);
    }

    /// <summary>With all thrusters along the axes, as on most ships, there's nothing to search for.</summary>
    private bool Simple(Vector3 u, out float force)
    {
        force = 0f;
        Vector3 all = Vector3.Zero;
        foreach (var t in _thrusters)
            all += Vector3.Max(t.Direction * new Vector3(MathF.Sign(u.X), MathF.Sign(u.Y), MathF.Sign(u.Z)), Vector3.Zero) * t.Limit;
        float most = float.MaxValue;
        if (!Fits(u.X, all.X) || !Fits(u.Y, all.Y) || !Fits(u.Z, all.Z))
            return false;
        MakeRoom(_thrusters.Count);
        for (int i = 0; i < _thrusters.Count; i++)
        {
            var (d, limit) = _thrusters[i];
            _best[i] = Of(d.X, u.X, all.X) + Of(d.Y, u.Y, all.Y) + Of(d.Z, u.Z, all.Z);

            double Of(float mine, float wanted, float together) =>
                mine * wanted > 1e-6f ? limit * Math.Min(1.0, (double)most * Math.Abs(wanted) / together) : 0;
        }
        force = most;
        return true;

        bool Fits(float wanted, float together)
        {
            if (MathF.Abs(wanted) < 1e-6f)
                return true;
            most = MathF.Min(most, together / MathF.Abs(wanted));
            return together > 0f;
        }
    }

    /// <summary>No thruster may brake harder than normal or has spent any thrust: then Simple's split is even.</summary>
    private bool AllNormal()
    {
        for (int i = 0; i < _thrusters.Count; i++)
            if (MathF.Abs(_thrusters[i].Limit - _normal[i]) > 1e-3f * _normal[i])
                return false;
        return true;
    }

    /// <summary>What a thruster's share is measured by. Without thrust of its own it can still push by easing off the
    /// thrusters opposite to it.</summary>
    private float Normal(int i) => _normal[i] > 0f ? _normal[i] : _normal[i % 6 < 3 ? i + 3 : i - 3];

    private void MakeRoom(int total)
    {
        if (_x.Length >= total)
            return;
        int size = total * 2;
        _found = new double[size]; _x = new double[size]; _best = new double[size]; _limit = new double[size]; _cost = new double[size];
        _ax = new double[size]; _ay = new double[size]; _az = new double[size];
        _basic = new bool[size]; _upper = new bool[size];
    }

    private double Run(Vector3 u, bool allowSkew)
    {
        int n = _thrusters.Count, push = n, count = n + 1 + (allowSkew ? 6 : 0), fixedAt = count, total = count + 3;
        MakeRoom(total);
        double sum = 0;
        foreach (var t in _thrusters)
            sum += t.Limit;
        Array.Clear(_x, 0, total);
        Array.Clear(_best, 0, total);
        if (sum <= 0)
            return 0;
        // Scaled so that all thrust together is 1.
        for (int i = 0; i < n; i++)
            Set(i, _thrusters[i].Direction, _thrusters[i].Limit / sum, -Effort);
        Set(push, -u, 2, 1);
        if (allowSkew)
            for (int i = 0; i < 6; i++)
                Set(n + 1 + i, (i < 3 ? 1f : -1f) * new Vector3(i % 3 == 0 ? 1 : 0, i % 3 == 1 ? 1 : 0, i % 3 == 2 ? 1 : 0), 2, -Skew);
        for (int i = 0; i < 3; i++)      // placeholders to start from; they can only be zero
            Set(fixedAt + i, new Vector3(i == 0 ? 1 : 0, i == 1 ? 1 : 0, i == 2 ? 1 : 0), 0, 0);

        Span<int> basis = [fixedAt, fixedAt + 1, fixedAt + 2];
        Span<double> inverse = [1, 0, 0, 0, 1, 0, 0, 0, 1];      // of the three basic columns, row by row
        Span<double> w = stackalloc double[3];
        foreach (int b in basis)
            _basic[b] = true;

        for (int step = 0; step < 40 + 4 * count; step++)
        {
            double y0 = 0, y1 = 0, y2 = 0;
            for (int r = 0; r < 3; r++)
            {
                double c = _cost[basis[r]];
                y0 += c * inverse[3 * r]; y1 += c * inverse[3 * r + 1]; y2 += c * inverse[3 * r + 2];
            }
            // The best candidate at first; later the first one, which can't go round in circles.
            int enter = -1;
            double gain = 1e-7;
            for (int j = 0; j < count; j++)
            {
                if (_basic[j] || _limit[j] <= 0)
                    continue;
                double g = _cost[j] - (y0 * _ax[j] + y1 * _ay[j] + y2 * _az[j]);
                if (_upper[j])
                    g = -g;
                if (g <= gain)
                    continue;
                enter = j;
                if (step >= 20 + count)
                    break;
                gain = g;
            }
            if (enter < 0)
                break;

            double sign = _upper[enter] ? -1 : 1, move = _limit[enter];
            int leave = -1;
            double pivot = 0;
            for (int r = 0; r < 3; r++)
            {
                w[r] = inverse[3 * r] * _ax[enter] + inverse[3 * r + 1] * _ay[enter] + inverse[3 * r + 2] * _az[enter];
                double change = -sign * w[r];
                if (Math.Abs(change) < 1e-9)
                    continue;
                double room = Math.Max(0, change > 0 ? (_limit[basis[r]] - _x[basis[r]]) / change : _x[basis[r]] / -change);
                if (room < move - 1e-12 || (room <= move + 1e-12 && leave >= 0 && Math.Abs(w[r]) > Math.Abs(pivot)))
                {
                    move = Math.Min(move, room);
                    leave = r;
                    pivot = w[r];
                }
            }
            for (int r = 0; r < 3; r++)
                _x[basis[r]] -= sign * move * w[r];
            _x[enter] += sign * move;
            if (leave < 0)
            {
                _upper[enter] = !_upper[enter];
                continue;
            }
            int left = basis[leave];
            _basic[left] = false;
            _upper[left] = _limit[left] > 0 && _x[left] > _limit[left] / 2;
            _x[left] = _upper[left] ? _limit[left] : 0;
            basis[leave] = enter;
            _basic[enter] = true;
            for (int c = 0; c < 3; c++)
                inverse[3 * leave + c] /= pivot;
            for (int r = 0; r < 3; r++)
                if (r != leave)
                    for (int c = 0; c < 3; c++)
                        inverse[3 * r + c] -= w[r] * inverse[3 * leave + c];
        }
        for (int i = 0; i < n; i++)
            _best[i] = Math.Clamp(_x[i], 0, _limit[i]) * sum;
        return Math.Max(0, _x[push]) * sum;
    }

    private void Set(int i, Vector3 column, double limit, double cost)
    {
        (_ax[i], _ay[i], _az[i]) = (column.X, column.Y, column.Z);
        _limit[i] = limit;
        _cost[i] = cost;
        _basic[i] = _upper[i] = false;
    }
}
