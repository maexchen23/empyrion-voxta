using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace VoxtaBridge
{
    /// <summary>
    /// NPC and creature classes from EClassConfig.ecf: base hit points (<c>MaxHealth</c>, inherited through <c>Ref:</c>),
    /// to tell big enemies (tanks, assault mechs, bosses) from normal ones. Game-free, unit-tested.
    /// </summary>
    /// <remarks>
    /// RE2 base values: normal enemies 150–1,100 (Sentinels 350–450, Mechanoid 600), big ones from 3,000 (smuggler boss,
    /// commanders), most 5,000–25,000 (AssaultMech 7,000, MechaBotTank 10,000, GuardMech 21,000). A POI-level buff, if the
    /// game applies one, scales a POI's enemies alike, so the base value still sorts them.
    /// </remarks>
    public sealed class EnemyClasses
    {
        /// <summary>Base hit points from which an enemy counts as big.</summary>
        public const int BigHp = 3000;

        /// <summary>Noteworthy enemies called out as big whatever their hit points (RE2: the Legionary, 1,000 HP).</summary>
        public static readonly string[] DefaultNotable = { "LegacySoldierLR" };

        readonly HashSet<string> notable = new HashSet<string>(DefaultNotable, StringComparer.Ordinal);

        /// <summary>More noteworthy classes (comma separated, e.g. from the bridge config).</summary>
        public void AddNotable(string list)
        {
            foreach (var n in (list ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0)) notable.Add(n);
        }

        static readonly Regex Header = new Regex(@"^\{\s*\+?Entity\s+Name:\s*(?<name>[^,\s#]+)\s*(?:,\s*Ref:\s*(?<ref>[^,\s#]+))?", RegexOptions.Compiled);
        static readonly Regex MaxHealth = new Regex(@"^\s*MaxHealth:\s*(?<hp>\d+)", RegexOptions.Compiled);

        readonly Dictionary<string, (string parent, int? hp)> classes = new Dictionary<string, (string, int?)>(StringComparer.Ordinal);

        public int Count => classes.Count;

        /// <summary>Reads one EClassConfig.ecf; later files (the scenario) replace classes of earlier ones (the base game).</summary>
        public void Load(TextReader reader)
        {
            string line, current = null, parent = null;
            int? hp = null;
            var depth = 0; // nested { Child … } blocks: their values are not the entity's
            void Flush() { if (current != null) classes[current] = (parent, hp); }
            while ((line = reader.ReadLine()) != null)
            {
                var h = Header.Match(line);
                if (h.Success)
                {
                    Flush();
                    current = h.Groups["name"].Value;
                    parent = h.Groups["ref"].Success ? h.Groups["ref"].Value : null;
                    hp = null;
                    depth = 0;
                    continue;
                }
                var t = line.TrimStart();
                if (t.StartsWith("{")) { depth++; continue; }
                if (t.StartsWith("}")) { if (depth > 0) depth--; continue; }
                if (current == null || hp != null || depth > 0) continue;
                var m = MaxHealth.Match(line);
                if (m.Success && int.TryParse(m.Groups["hp"].Value, out var v)) hp = v;
            }
            Flush();
        }

        /// <summary>Base hit points of a class (inherited), or null when unknown.</summary>
        public int? Hp(string className)
        {
            var name = className;
            for (var depth = 0; name != null && depth < 10; depth++)
            {
                if (!classes.TryGetValue(name, out var c)) return null;
                if (c.hp != null) return c.hp;
                name = c.parent;
            }
            return null;
        }

        /// <summary>A big enemy: base HP at least <see cref="BigHp"/>, or on the noteworthy list. Corpse props (<c>Dead…</c> classes) never count.</summary>
        public bool IsBig(string className) =>
            !IsCorpse(className) && (notable.Contains(className) || Hp(className) is int hp && hp >= BigHp);

        public static bool IsCorpse(string className) =>
            className != null && (className.StartsWith("Dead", StringComparison.Ordinal) || className.StartsWith("Eden_Dead", StringComparison.Ordinal));

        /// <summary>A readable name when the game has none: "Eden_ZiraxInfectedRed" → "Zirax Infected Red".</summary>
        public static string Tidy(string className)
        {
            if (string.IsNullOrEmpty(className)) return className;
            var s = className.StartsWith("Eden_", StringComparison.Ordinal) ? className.Substring(5) : className;
            s = Regex.Replace(s, @"(?<=[a-z])(?=[A-Z0-9])|(?<=[A-Z])(?=[A-Z][a-z])", " ").Replace('_', ' ');
            return Regex.Replace(s, @"\s+", " ").Trim();
        }
    }
}
