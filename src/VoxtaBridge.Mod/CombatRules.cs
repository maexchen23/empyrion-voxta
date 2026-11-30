using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace VoxtaBridge
{
    /// <summary>Ground combat rules (game-free, unit-tested): event arguments, POI clock and owner, big enemies, low ammo.</summary>
    public static class CombatRules
    {
        /// <summary>Hostiles within this distance of the player are on the sensor sweep (POI defenders spawn closer than that).</summary>
        public const double SweepMeters = 150;
        /// <summary>Further than this from the POI, its clock pauses.</summary>
        public const double AwayMeters = 1000;
        /// <summary>An NPC that hit the player this recently counts as the killer when the player dies.</summary>
        public static readonly TimeSpan KillerWindow = TimeSpan.FromSeconds(20);

        static readonly Regex Actor = new Regex(@"^'(?<name>.*)',\s*(?<structure>id=)?(?<id>-?\d+)", RegexOptions.Compiled);

        /// <summary>
        /// One actor of a mod API game event, from its text (the argument types are internal): <c>'Player1', 4080</c> (a
        /// player or NPC: name or class, entity id) or <c>'Test Hauler', id=18001, cIdx=4</c> (a structure).
        /// </summary>
        public static bool TryActor(string text, out string name, out int id, out bool structure)
        {
            name = null; id = 0; structure = false;
            var m = Actor.Match(text ?? "");
            if (!m.Success || !int.TryParse(m.Groups["id"].Value, out id)) return false;
            name = m.Groups["name"].Value;
            structure = m.Groups["structure"].Success;
            return true;
        }

        /// <summary>"4 Zirax Sentinels, 2 Mechanoids and 1 Mecha Bot Tank": counts by name, biggest first.</summary>
        public static string CountText(IEnumerable<(string name, int count)> counts, int max = 4)
        {
            var list = counts.Where(c => c.count > 0).OrderByDescending(c => c.count).ThenBy(c => c.name, StringComparer.Ordinal).ToList();
            if (list.Count == 0) return "";
            var parts = list.Take(max).Select(c => $"{c.count} {c.name}").ToList();
            var rest = list.Skip(max).Sum(c => c.count);
            if (rest > 0) parts.Add($"{rest} other");
            return parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[parts.Count - 1];
        }
    }

    /// <summary>
    /// Who owns a POI, to notice a regenerated one (multiplayer: a destroyed POI can come back after some days): the owner
    /// it was first seen with, and whether it has lost its core since. Back to that owner with a core after losing it =
    /// a new POI (new stats). A player who places their own core and claims it is not.
    /// </summary>
    public sealed class PoiOwner
    {
        /// <summary>Owner ("group/id") when first seen with a core; null until then.</summary>
        public string Original;
        /// <summary>The core is gone (destroyed) and hasn't come back yet.</summary>
        public bool LostCore;

        /// <summary>One look at the POI. True: it is a fresh POI now, start new stats.</summary>
        public bool Update(string owner, bool hasCore)
        {
            if (Original == null)
            {
                // first seen without a core: the owner is only known once a core shows up (no reset then)
                if (hasCore) { Original = owner; LostCore = false; }
                return false;
            }
            if (!hasCore) { LostCore = true; return false; }
            if (!LostCore) return false;
            LostCore = false;
            return owner == Original;
        }
    }

    /// <summary>Time spent at a POI: counts while the player is within <see cref="CombatRules.AwayMeters"/>, stops for good when the core is down.</summary>
    public sealed class PoiClock
    {
        public double Seconds;

        /// <summary>Adds the time since the last look; gaps over half a minute (a disconnect, a server hiccup) don't count.</summary>
        public void Tick(double dtSeconds, double distance, bool coreDown)
        {
            if (coreDown || distance > CombatRules.AwayMeters || dtSeconds <= 0 || dtSeconds > 30) return;
            Seconds += dtSeconds;
        }
    }

    /// <summary>Big enemies: each one announced once, when it first shows up on the sweep.</summary>
    public sealed class BigEnemyWatch
    {
        readonly HashSet<int> seen = new HashSet<int>();
        readonly Queue<int> order = new Queue<int>();

        /// <summary>The big ones among <paramref name="sweep"/> not announced before.</summary>
        public List<T> Fresh<T>(IEnumerable<T> sweep, Func<T, int> id, Func<T, bool> big)
        {
            var fresh = new List<T>();
            foreach (var x in sweep)
            {
                if (!big(x) || !seen.Add(id(x))) continue;
                order.Enqueue(id(x));
                fresh.Add(x);
            }
            while (order.Count > 500) seen.Remove(order.Dequeue());
            return fresh;
        }
    }

    /// <summary>
    /// Low ammo of the held weapon: warns once when what is left (loaded + carried) is down to two magazines, again only
    /// after it was back above three. Per weapon type.
    /// </summary>
    public sealed class AmmoWatch
    {
        public const double WarnMagazines = 2, RearmMagazines = 3;
        readonly HashSet<string> warned = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>True when the warning is due now.</summary>
        public bool Check(string weapon, long rounds, int magazine)
        {
            if (weapon == null || magazine <= 0 || rounds < 0) return false;
            if (warned.Contains(weapon))
            {
                if (rounds > RearmMagazines * magazine) warned.Remove(weapon);
                return false;
            }
            if (rounds > WarnMagazines * magazine) return false;
            warned.Add(weapon);
            return true;
        }
    }

    /// <summary>
    /// The weapon the player fires, and the shots: the toolbar weapons' loaded ammo between two looks (API1 player info,
    /// about a second apart). The stack whose ammo dropped is being fired, so it's the one in hand; every drop counts as
    /// shots, a rise is a reload (shots between a reload and the next look are missed: a lower bound). The game's
    /// "item in hand" event doesn't say whose hand, so this is how the bridge knows the held weapon. A stack is keyed by
    /// slot and item, so moving it around is no drop. Callers pass weapons only (token stacks keep their token id in the
    /// ammo field).
    /// </summary>
    public sealed class FiringTracker
    {
        Dictionary<(int slot, int item), long> last = new Dictionary<(int, int), long>();

        /// <summary>Item id of the weapon fired last, or null before the first shot.</summary>
        public int? Weapon { get; private set; }

        /// <summary>Shots since the last look.</summary>
        public long Look(IEnumerable<(int slot, int item, long ammo)> weapons)
        {
            long total = 0, most = 0;
            var now = new Dictionary<(int, int), long>();
            foreach (var (slot, item, ammo) in weapons)
            {
                now[(slot, item)] = ammo;
                if (!last.TryGetValue((slot, item), out var before) || ammo >= before) continue;
                total += before - ammo;
                if (before - ammo > most) { most = before - ammo; Weapon = item; }
            }
            last = now;
            return total;
        }
    }

    /// <summary>
    /// A boss block's fight, told twice: when it first loses hit points while watched, and when it passes half. The
    /// percentage is absolute (hit points minus damage): the block is destroyed at 0 whatever damage it started with.
    /// Per block (key = position).
    /// </summary>
    public sealed class BossWatch
    {
        sealed class State { public long Last; public bool Started, Half, Prop; }

        /// <summary>
        /// A boss block first seen at or below this much HP is a scripted prop, not a fight: some POIs build a boss in
        /// almost destroyed and finish it with a blast (RE2 Abandoned Factory: MechatankBoss at 6 of 12,500 HP, blown up
        /// by an explosive block after a switch). Left out of the context and never announced.
        /// </summary>
        public const int PropPercent = 10;

        /// <summary>True for a block first seen as a prop (see <see cref="PropPercent"/>).</summary>
        public bool IsProp(string key) => blocks.TryGetValue(key, out var st) && st.Prop;
        readonly Dictionary<string, State> blocks = new Dictionary<string, State>(StringComparer.Ordinal);

        /// <summary>Hit points left in percent (0–100).</summary>
        public static int Percent(long damage, long hitPoints) =>
            hitPoints <= 0 ? 0 : (int)Math.Max(0, Math.Min(100, Math.Round(100.0 * (hitPoints - damage) / hitPoints)));

        /// <summary>One look at a boss block: "started", "half" or null.</summary>
        public string Look(string key, long damage, long hitPoints)
        {
            if (hitPoints <= 0) return null;
            if (!blocks.TryGetValue(key, out var st))
            {
                blocks[key] = new State { Last = damage, Half = damage * 2 >= hitPoints, Prop = Percent(damage, hitPoints) <= PropPercent };
                return null;
            }
            if (st.Prop) return null;
            var hit = damage > st.Last;
            st.Last = damage;
            if (!st.Started && hit) { st.Started = true; return "started"; }
            if (st.Started && !st.Half && damage * 2 >= hitPoints) { st.Half = true; return "half"; }
            return null;
        }
    }
}
