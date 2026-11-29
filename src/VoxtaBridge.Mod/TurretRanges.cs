using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace VoxtaBridge
{
    /// <summary>
    /// How far a structure's turrets reach (game-free, unit-tested): turret block → <c>WeaponItem</c> (BlocksConfig.ecf)
    /// → that item's <c>Range</c> (planets and moons) and <c>RangeSpace</c> (space; ItemsConfig.ecf). Entries inherit
    /// through <c>Ref</c>; load the base game first, then the scenario. Sentry guns, drills, tool turrets and collision
    /// helpers don't count.
    /// </summary>
    public sealed class TurretRanges
    {
        sealed class Entry
        {
            public string Ref, WeaponItem;
            public double? Range, RangeSpace;
        }

        readonly Dictionary<string, Entry> blocks = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Entry> items = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        static readonly Regex Name = new Regex(@"\bName:\s*""?(?<n>[A-Za-z0-9_]+)", RegexOptions.Compiled);
        static readonly Regex Ref = new Regex(@"\bRef:\s*""?(?<n>[A-Za-z0-9_]+)", RegexOptions.Compiled);
        static readonly Regex Ignored = new Regex(@"Sentry|Drill|Tool|Collision|Radar", RegexOptions.IgnoreCase);

        public void LoadBlocks(TextReader reader) => Load(reader, blocks);
        public void LoadItems(TextReader reader) => Load(reader, items);

        static void Load(TextReader reader, Dictionary<string, Entry> into)
        {
            string line;
            var depth = 0;
            Entry cur = null;
            // a value set by a later file replaces the earlier one; within one entry the first firing mode wins
            bool range = false, space = false;
            while ((line = reader.ReadLine()) != null)
            {
                var hash = line.IndexOf('#');
                var t = (hash >= 0 ? line.Substring(0, hash) : line).Trim();
                if (t.Length == 0) continue;
                if (t[0] == '{')
                {
                    if (++depth != 1) continue;
                    cur = null;
                    range = space = false;
                    var n = Name.Match(t);
                    if (!n.Success) continue;
                    if (!into.TryGetValue(n.Groups["n"].Value, out cur)) into[n.Groups["n"].Value] = cur = new Entry();
                    var r = Ref.Match(t);
                    if (r.Success) cur.Ref = r.Groups["n"].Value;
                    continue;
                }
                if (t[0] == '}')
                {
                    depth = Math.Max(0, depth - 1);
                    if (depth == 0) cur = null;
                    continue;
                }
                if (cur == null) continue;
                var colon = t.IndexOf(':');
                if (colon <= 0) continue;
                var key = t.Substring(0, colon);
                var value = t.Substring(colon + 1).Split(',')[0].Trim().Trim('"');
                if (key == "WeaponItem") cur.WeaponItem = value;
                else if (key == "Range" && !range && Number(value) is double a) { cur.Range = a; range = true; }
                else if (key == "RangeSpace" && !space && Number(value) is double b) { cur.RangeSpace = b; space = true; }
            }
        }

        static double? Number(string s) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : (double?)null;

        static T Inherited<T>(Dictionary<string, Entry> from, string name, Func<Entry, T> get)
        {
            for (var i = 0; i < 10 && name != null && from.TryGetValue(name, out var e); i++, name = e.Ref)
            {
                var v = get(e);
                if (v != null) return v;
            }
            return default;
        }

        /// <summary>
        /// The block a name from a prefab header stands for: the longest known block name it starts with (the header text
        /// runs into the following bytes, e.g. "TurretPOIFlakT24").
        /// </summary>
        string Block(string token)
        {
            for (var len = token.Length; len > "Turret".Length; len--)
            {
                var n = token.Substring(0, len);
                if (blocks.ContainsKey(n)) return n;
            }
            return null;
        }

        /// <summary>The reach in metres of one turret block (null: no counting turret, or no range known).</summary>
        public double? Of(string block, bool space)
        {
            var name = block == null ? null : Block(block);
            if (name == null || Ignored.IsMatch(name)) return null;
            var weapon = Inherited(blocks, name, e => e.WeaponItem);
            if (weapon == null) return null;
            var ground = Inherited(items, weapon, e => e.Range);
            return space ? Inherited(items, weapon, e => e.RangeSpace) ?? ground : ground;
        }

        /// <summary>The longest reach among the turrets of a prefab; null when it has none that count.</summary>
        public double? Longest(IEnumerable<string> turretNames, bool space)
        {
            var all = (turretNames ?? Enumerable.Empty<string>()).Select(n => Of(n, space)).Where(r => r > 0).ToList();
            return all.Count == 0 ? (double?)null : all.Max();
        }
    }
}
