using System;
using System.Collections.Generic;
using System.Linq;

namespace VoxtaBridge
{
    /// <summary>
    /// Planet maps wrap around east-west (x): crossing one edge comes out at the other. North-south and space don't wrap
    /// (width 0).
    /// </summary>
    public static class WorldWrap
    {
        /// <summary>
        /// The map's width for a planet size (global.db <c>Playfields.planetsize</c>): a size n planet spans
        /// x = ±1024·2ⁿ m (inferred from object positions in saves).
        /// </summary>
        public static double Width(int planetSize) => planetSize < 1 || planetSize > 12 ? 0 : 2048.0 * (1 << planetSize);

        /// <summary>An east-west difference the short way round.</summary>
        public static double Delta(double dx, double width) => width > 0 ? Math.IEEERemainder(dx, width) : dx;
    }

    /// <summary>Recent positions of something, for its velocity (the mod API has none). Times in seconds.</summary>
    public sealed class Track
    {
        public const double Keep = 25, VelocityWindow = 6, MaxSpeed = 600;
        readonly List<(double t, double x, double y, double z)> samples = new List<(double, double, double, double)>();

        /// <summary>East-west map width, 0 = no wrap. Stored x values run on past the edge, so crossing it is no jump.</summary>
        public double Width;

        public bool Empty => samples.Count == 0;
        public (double t, double x, double y, double z) Last => samples[samples.Count - 1];

        public void Add(double t, double x, double y, double z)
        {
            if (samples.Count > 0)
            {
                var p = Last;
                if (t <= p.t) return;
                x = p.x + WorldWrap.Delta(x - p.x, Width);
                // a warp or teleport: what was before says nothing about where it is heading
                if (Math.Sqrt(Sq(x - p.x) + Sq(y - p.y) + Sq(z - p.z)) / (t - p.t) > MaxSpeed) samples.Clear();
            }
            samples.Add((t, x, y, z));
            samples.RemoveAll(s => t - s.t > Keep);
        }

        /// <summary>Average over the last few seconds; zero while there is less than a second of history.</summary>
        public (double x, double y, double z) Velocity()
        {
            if (samples.Count < 2) return (0, 0, 0);
            var b = Last;
            var a = samples.First(s => b.t - s.t <= VelocityWindow);
            var dt = b.t - a.t;
            return dt < 1 ? (0, 0, 0) : ((b.x - a.x) / dt, (b.y - a.y) / dt, (b.z - a.z) / dt);
        }

        /// <summary>The height (y) stayed within the band for the whole of the last <paramref name="seconds"/>.</summary>
        public bool LevelFor(double seconds, double band)
        {
            if (samples.Count < 2 || Last.t - samples[0].t < seconds - 0.5) return false;
            var recent = samples.Where(s => Last.t - s.t <= seconds + 0.5).ToList();
            return recent.Max(s => s.y) - recent.Min(s => s.y) <= band;
        }

        static double Sq(double v) => v * v;
    }

    /// <summary>One armed hostile structure or vessel as seen now.</summary>
    public sealed class Threat
    {
        public long Id;
        public string Name, Faction;
        public bool Vessel;
        /// <summary>Turret blocks without sentry guns (from the prefab), to pick the main structure of a group.</summary>
        public int Turrets;
        public double Range, X, Y, Z, Vx, Vy, Vz;
    }

    /// <summary>
    /// A warning to give for a group. It is named after the main structure (most turrets); distance, time and range are
    /// those of the member whose reach comes first.
    /// </summary>
    public sealed class ThreatWarning
    {
        public Threat Lead;
        /// <summary>Further armed structures of the lead's group, covered by this warning.</summary>
        public int Others;
        public double Distance, EtaSeconds, Range;
    }

    /// <summary>
    /// When to warn about turrets (game-free, unit-tested): the player's course brings them within
    /// a margin × range (<see cref="PlanetMargin"/>, <see cref="SpaceMargin"/>) in the next <see cref="Horizon"/> seconds
    /// (or they are already there). Not while they
    /// fly level well above it (exploring a planet). Structures of one faction chained by <see cref="ClusterLink"/> are one
    /// group (a base and its outposts): one warning for all of it until the player has left it again. Vessels are on their
    /// own.
    /// </summary>
    public sealed class ThreatRules
    {
        public const double PlanetMargin = 1.25, SpaceMargin = 2.0, Horizon = 30, Rearm = 1.5, ClusterLink = 1500;
        public const double LevelSeconds = 20, LevelBand = 100, LevelHeight = 1.0;

        /// <summary>
        /// Warned target → how far out the player must be from it before its group warns again. That is beyond where the
        /// warning came from: a prediction can fire far outside <see cref="Rearm"/> × radius.
        /// </summary>
        readonly Dictionary<long, double> warned = new Dictionary<long, double>();

        /// <summary>East-west map width of the playfield, 0 = no wrap.</summary>
        public double Width;

        public void Reset() => warned.Clear();

        /// <summary>Seconds until the distance drops to <paramref name="radius"/> on the current courses, 0 when inside, null if not within the horizon.</summary>
        public static double? TimeToReach(double rx, double ry, double rz, double vx, double vy, double vz, double radius)
        {
            var c = rx * rx + ry * ry + rz * rz - radius * radius;
            if (c <= 0) return 0;
            var a = vx * vx + vy * vy + vz * vz;
            var b = 2 * (rx * vx + ry * vy + rz * vz);
            if (a < 1e-6 || b >= 0) return null;
            var disc = b * b - 4 * a * c;
            if (disc < 0) return null;
            var t = (-b - Math.Sqrt(disc)) / (2 * a);
            return t <= Horizon ? t : (double?)null;
        }

        /// <param name="player">The player's (ship's) track, latest sample = now.</param>
        /// <param name="planet">True on planets and moons, where height means something.</param>
        public List<ThreatWarning> Check(Track player, IReadOnlyList<Threat> threats, bool planet)
        {
            var result = new List<ThreatWarning>();
            if (player.Empty) return result;
            var (_, px, py, pz) = player.Last;
            var (vx, vy, vz) = player.Velocity();
            var level = planet && player.LevelFor(LevelSeconds, LevelBand);

            var margin = planet ? PlanetMargin : SpaceMargin;
            foreach (var group in Groups(threats))
            {
                if (group.Any(t => warned.ContainsKey(t.Id)))
                {
                    var left = group.All(t => Dist(px, py, pz, t.X, t.Y, t.Z) > (warned.TryGetValue(t.Id, out var away) ? away : t.Range * margin * Rearm));
                    if (!left)
                    {
                        // members discovered later belong to the warning already given
                        foreach (var t in group.Where(t => !warned.ContainsKey(t.Id))) warned[t.Id] = t.Range * margin * Rearm;
                        continue;
                    }
                    foreach (var t in group) warned.Remove(t.Id);
                }

                var due = new List<(Threat t, double eta)>();
                foreach (var t in group)
                {
                    var eta = TimeToReach(WorldWrap.Delta(t.X - px, Width), t.Y - py, t.Z - pz, t.Vx - vx, t.Vy - vy, t.Vz - vz, t.Range * margin);
                    if (eta == null || level && py - t.Y >= t.Range * LevelHeight) continue;
                    due.Add((t, eta.Value));
                }
                if (due.Count == 0) continue;

                var (first, soonest) = due.OrderBy(d => d.eta).ThenByDescending(d => d.t.Range).First();
                var main = group.OrderByDescending(t => t.Turrets).ThenByDescending(t => t.Range).ThenBy(t => Dist(px, py, pz, t.X, t.Y, t.Z)).First();
                var distance = Dist(px, py, pz, first.X, first.Y, first.Z);
                var radius = first.Range * margin;
                var leave = Math.Max(radius * Rearm, distance + radius * (Rearm - 1));
                foreach (var t in group) warned[t.Id] = leave;
                result.Add(new ThreatWarning { Lead = main, Others = group.Count - 1, Distance = distance, EtaSeconds = soonest, Range = first.Range });
            }
            return result.OrderBy(w => w.EtaSeconds).ToList();
        }

        /// <summary>Single linkage: static structures of the same faction within <see cref="ClusterLink"/> of each other.</summary>
        List<List<Threat>> Groups(IReadOnlyList<Threat> threats)
        {
            var parent = Enumerable.Range(0, threats.Count).ToArray();
            int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
            for (var i = 0; i < threats.Count; i++)
                for (var k = i + 1; k < threats.Count; k++)
                {
                    var a = threats[i];
                    var b = threats[k];
                    if (!a.Vessel && !b.Vessel && a.Faction == b.Faction && Dist(a.X, a.Y, a.Z, b.X, b.Y, b.Z) <= ClusterLink)
                        parent[Find(k)] = Find(i);
                }
            return Enumerable.Range(0, threats.Count).GroupBy(Find).Select(g => g.Select(i => threats[i]).ToList()).ToList();
        }

        double Dist(double ax, double ay, double az, double bx, double by, double bz)
        {
            var dx = WorldWrap.Delta(ax - bx, Width);
            return Math.Sqrt(dx * dx + (ay - by) * (ay - by) + (az - bz) * (az - bz));
        }
    }
}
