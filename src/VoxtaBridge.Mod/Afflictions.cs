using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace VoxtaBridge
{
    /// <summary>One status effect from StatusEffects.ecf.</summary>
    public sealed class StatusEffectDef
    {
        public string Name, Type, OnExpired;
        public double Duration;
        public bool NextIsWorse;
        /// <summary>Restores health while it runs (a med item working): a child modifier with <c>Stat: health</c> and a positive
        /// <c>Amount</c>. The type <c>healthup</c> alone isn't enough: Well Fed, Rested and the body temperature effects have it too.</summary>
        public bool RestoresHealth;
        public bool Healing => RestoresHealth;
        /// <summary>Health restored per second while it runs (child modifiers <c>Stat: health</c>, <c>Amount</c> per <c>Rate</c> s).</summary>
        public double HealPerSecond;
    }

    /// <summary>An item that treats status effects (its <c>Eat</c> child): cures (<c>Debuff:</c>), eases (<c>BuffMod:</c>).</summary>
    public sealed class MedItem
    {
        public string Name;
        /// <summary>ItemsConfig id; not the game's runtime item id (use the inventory's id to find the item).</summary>
        public int Id;
        public int Price;
        public double AddHealth, AddFood;
        public string Buff;
        public List<string> Cures = new List<string>();
        public List<string> Eases = new List<string>();
    }

    /// <summary>
    /// Status effects and the items that treat them, from the scenario configs (game-free, unit-tested). An affliction is
    /// an effect some item cures or eases (so buffs like Well Fed don't count).
    /// </summary>
    public sealed class Afflictions
    {
        static readonly Regex EffectHeader = new Regex(@"^\{\s*\+?StatusEffect\s+Name:\s*(?<name>[^,\s#]+)", RegexOptions.Compiled);
        static readonly Regex ItemHeader = new Regex(@"^\{\s*\+?Item\s+Id:\s*(?<id>\d+)\s*,\s*Name:\s*(?<name>[^,\s#]+)", RegexOptions.Compiled);
        static readonly Regex KeyValue = new Regex(@"^\s*(?<key>[A-Za-z]+):\s*(?<value>.*?)\s*(#.*)?$", RegexOptions.Compiled);

        readonly Dictionary<string, StatusEffectDef> effects = new Dictionary<string, StatusEffectDef>(StringComparer.Ordinal);
        readonly Dictionary<string, MedItem> items = new Dictionary<string, MedItem>(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, StatusEffectDef> Effects => effects;
        public IEnumerable<MedItem> Items => items.Values;

        /// <summary>StatusEffects.ecf (base game first, then the scenario: same names are replaced). Top-level values only.</summary>
        public void LoadEffects(TextReader reader)
        {
            string line;
            StatusEffectDef cur = null;
            var depth = 0;
            string childStat = null;
            double childAmount = 0, childRate = 1;
            while ((line = reader.ReadLine()) != null)
            {
                var h = EffectHeader.Match(line);
                if (h.Success) { cur = new StatusEffectDef { Name = h.Groups["name"].Value }; effects[cur.Name] = cur; depth = 0; continue; }
                var t = line.TrimStart();
                if (t.StartsWith("{")) { depth++; childStat = null; childAmount = 0; childRate = 1; continue; }
                if (t.StartsWith("}"))
                {
                    if (depth > 0)
                    {
                        if (cur != null && depth == 1 && string.Equals(childStat, "health", StringComparison.OrdinalIgnoreCase) && childAmount > 0)
                        {
                            cur.RestoresHealth = true;
                            cur.HealPerSecond += childAmount / Math.Max(0.1, childRate);
                        }
                        depth--;
                    }
                    else cur = null;
                    continue;
                }
                if (cur == null) continue;
                var kv = KeyValue.Match(line);
                if (!kv.Success) continue;
                var v = kv.Groups["value"].Value.Trim().Trim('"');
                if (depth > 0)
                {
                    // child modifiers: what they change
                    if (kv.Groups["key"].Value == "Stat") childStat = v;
                    else if (kv.Groups["key"].Value == "Amount") double.TryParse(v.Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out childAmount);
                    else if (kv.Groups["key"].Value == "Rate") double.TryParse(v.Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out childRate);
                    continue;
                }
                switch (kv.Groups["key"].Value)
                {
                    case "Duration": double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out cur.Duration); break;
                    case "Type": cur.Type = v; break;
                    case "OnExpired": cur.OnExpired = v.Length > 0 ? v : null; break;
                    case "NextIsWorse": cur.NextIsWorse = v.StartsWith("true", StringComparison.OrdinalIgnoreCase); break;
                }
            }
        }

        /// <summary>ItemsConfig.ecf: the items with cures/eases/a buff (later files replace earlier ones of the same name).</summary>
        public void LoadItems(TextReader reader)
        {
            string line;
            MedItem cur = null;
            var depth = 0;
            void Flush() { if (cur != null && (cur.Cures.Count > 0 || cur.Eases.Count > 0 || cur.Buff != null || cur.AddHealth != 0)) items[cur.Name] = cur; }
            while ((line = reader.ReadLine()) != null)
            {
                var h = ItemHeader.Match(line);
                if (h.Success) { Flush(); cur = new MedItem { Name = h.Groups["name"].Value, Id = int.Parse(h.Groups["id"].Value, CultureInfo.InvariantCulture) }; depth = 0; continue; }
                var t = line.TrimStart();
                if (t.StartsWith("{")) { depth++; continue; }
                if (t.StartsWith("}")) { if (depth > 0) depth--; else { Flush(); cur = null; } continue; }
                if (cur == null) continue;
                var kv = KeyValue.Match(line);
                if (!kv.Success) continue;
                var raw = kv.Groups["value"].Value;
                // "Debuff: "A,B", display: EffectiveAgainst" or "Debuff: A, display: …": the list is the quoted part or the first field
                var list = raw.StartsWith("\"") ? raw.Substring(1, Math.Max(0, raw.IndexOf('"', 1) - 1)) : raw.Split(',')[0];
                switch (kv.Groups["key"].Value)
                {
                    case "MarketPrice":
                        int.TryParse(raw.Split(',')[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out cur.Price); break;
                    case "AddHealth":
                        double.TryParse(raw.Split(',')[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out cur.AddHealth); break;
                    case "AddFood":
                        double.TryParse(raw.Split(',')[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out cur.AddFood); break;
                    case "Buff":
                        cur.Buff = list.Trim(); break;
                    case "Debuff":
                        cur.Cures.AddRange(list.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0)); break;
                    case "BuffMod":
                        cur.Eases.AddRange(list.Split(';').Select(s => s.Split(',')[0].Trim()).Where(s => s.Length > 0)); break;
                }
            }
            Flush();
        }

        public bool IsAffliction(string effect) => items.Values.Any(i => i.Cures.Contains(effect) || i.Eases.Contains(effect));

        public MedItem Item(string name) => name != null && items.TryGetValue(name, out var i) ? i : null;

        /// <summary>Items that cure the effect, cheapest first (the one to use or bring).</summary>
        public List<MedItem> CuresFor(string effect) =>
            items.Values.Where(i => i.Cures.Contains(effect)).OrderBy(i => i.Price <= 0 ? int.MaxValue : i.Price).ThenBy(i => i.Name, StringComparer.Ordinal).ToList();

        /// <summary>Items that only ease the effect (shorter, milder), cheapest first.</summary>
        public List<MedItem> EasersFor(string effect) =>
            items.Values.Where(i => i.Eases.Contains(effect) && !i.Cures.Contains(effect)).OrderBy(i => i.Price <= 0 ? int.MaxValue : i.Price).ToList();
    }

    /// <summary>One effect running on the player, from the player file.</summary>
    public sealed class ActiveEffect
    {
        public string Name;
        /// <summary>Duration 0: the effect has no timer (the file holds no elapsed time for it either).</summary>
        public double Elapsed, Duration;
        public bool Untimed => Duration <= 0;
    }

    /// <summary>
    /// The player's running status effects, from the binary player file (<c>Saves/Games/&lt;game&gt;/Players/&lt;steamId&gt;.ply</c>).
    /// The game rewrites it every 120 s and at once when an effect starts or ends. The format is undocumented: per effect
    /// a length-prefixed name, and some bytes before it the elapsed and total seconds as floats (seen: 131.7 / 180 for a
    /// Dermal Burn, the gap to the name 20–24 bytes). So for each known effect name the float equal to its configured
    /// duration is searched shortly before the name, and the elapsed time is the float before that. Anything that doesn't
    /// fit is left out: the list goes quiet rather than wrong when an update changes the format.
    /// </summary>
    public static class PlayerEffects
    {
        const int SearchBack = 64;

        public static List<ActiveEffect> Parse(byte[] file, IReadOnlyDictionary<string, StatusEffectDef> known)
        {
            var found = new List<ActiveEffect>();
            if (file == null) return found;
            foreach (var def in known.Values)
            {
                if (def.Name.Length == 0 || def.Name.Length > 255) continue;
                var name = Encoding.ASCII.GetBytes(def.Name);
                var pattern = new byte[name.Length + 1];
                pattern[0] = (byte)name.Length;
                Array.Copy(name, 0, pattern, 1, name.Length);
                for (var at = IndexOf(file, pattern, 0); at >= 0; at = IndexOf(file, pattern, at + 1))
                {
                    // the name must end there (not a longer name with this one as its start)
                    var end = at + pattern.Length;
                    if (end < file.Length && IsNameChar(file[end])) continue;
                    if (def.Duration <= 0)
                    {
                        // no timer (Sepsis, Radiation Burn, …: until cured or the cause is gone): no floats to match,
                        // so the entry marker every effect record has right before its name (int32 3) must be there
                        if (at >= 4 && file[at - 4] == 3 && file[at - 3] == 0 && file[at - 2] == 0 && file[at - 1] == 0)
                            found.Add(new ActiveEffect { Name = def.Name, Elapsed = 0, Duration = 0 });
                        continue;
                    }
                    for (var d = at - 8; d >= Math.Max(4, at - SearchBack); d--)
                    {
                        var duration = BitConverter.ToSingle(file, d);
                        if (Math.Abs(duration - def.Duration) > 0.05) continue;
                        var elapsed = BitConverter.ToSingle(file, d - 4);
                        if (float.IsNaN(elapsed) || elapsed < 0 || elapsed > def.Duration + 1) continue;
                        found.Add(new ActiveEffect { Name = def.Name, Elapsed = elapsed, Duration = def.Duration });
                        break;
                    }
                }
            }
            return found;
        }

        /// <summary>
        /// One entry per effect: the file can list an effect twice (an old entry that stopped counting next to a new
        /// one, e.g. a Fever left at 86/90 s after it had turned into Dehydration); the newest (least elapsed) counts.
        /// </summary>
        public static List<ActiveEffect> Newest(List<ActiveEffect> parsed) =>
            parsed.GroupBy(e => e.Name, StringComparer.Ordinal).Select(g => g.OrderBy(e => e.Elapsed).First()).ToList();

        static bool IsNameChar(byte b) => (b >= 'a' && b <= 'z') || (b >= 'A' && b <= 'Z') || (b >= '0' && b <= '9') || b == '_';

        static int IndexOf(byte[] data, byte[] pattern, int from)
        {
            for (var i = from; i <= data.Length - pattern.Length; i++)
            {
                if (data[i] != pattern[0]) continue;
                var ok = true;
                for (var k = 1; k < pattern.Length && ok; k++) ok = data[i + k] == pattern[k];
                if (ok) return i;
            }
            return -1;
        }
    }

    /// <summary>
    /// When to call out an affliction: active for <see cref="After"/> (whether or not the player carries a cure: the
    /// character offers to treat it either way). Once per running instance: a new one starts when the effect was gone or
    /// its timer is back under the limit.
    /// </summary>
    public sealed class AfflictionWatch
    {
        public static readonly TimeSpan After = TimeSpan.FromMinutes(1);
        readonly HashSet<string> told = new HashSet<string>(StringComparer.Ordinal);

        /// <param name="elapsedNow">Seconds the effect has been running now.</param>
        public bool Due(string effect, double elapsedNow)
        {
            if (elapsedNow < After.TotalSeconds) { told.Remove(effect); return false; }
            return told.Add(effect);
        }

        /// <summary>After each look: forget the effects that ended.</summary>
        public void Keep(IEnumerable<string> active) => told.IntersectWith(active);
    }

    /// <summary>
    /// The game's status effect console command (<c>se</c> / <c>statuseffect</c>), the only way to end a player's status
    /// effect early besides the item itself. Game-free part: which commands the bridge may run (unit-tested).
    /// </summary>
    public static class StatusEffectCommand
    {
        static readonly Regex EffectName = new Regex(@"^[A-Za-z][A-Za-z0-9_]{0,63}$", RegexOptions.Compiled);

        /// <summary>
        /// The console command for an action ("list", "add" for buff items, "remove" for cures), or null when the action or
        /// name isn't allowed. One effect by name only: no "remove all", no other entity.
        /// </summary>
        public static string Build(string action, string effect)
        {
            var name = effect?.Trim();
            var valid = name != null && EffectName.IsMatch(name);
            switch ((action ?? "").Trim().ToLowerInvariant())
            {
                case "list": return "se -l";
                case "add": return valid ? $"se {name}" : null;
                case "remove": return valid ? $"se {name} -r" : null;
                default: return null;
            }
        }

        /// <summary>Whether a command is one <see cref="Build"/> makes (the playfield server checks again before running it).</summary>
        public static bool Allowed(string command)
        {
            if (command == "se -l") return true;
            var parts = (command ?? "").Split(' ');
            if (parts.Length == 2 && parts[0] == "se") return Build("add", parts[1]) == command;
            if (parts.Length == 3 && parts[0] == "se" && parts[2] == "-r") return Build("remove", parts[1]) == command;
            return false;
        }
    }

    /// <summary>Which med items may be used without being named: the rare and expensive ones only on request.</summary>
    public sealed class MedPolicy
    {
        /// <summary>RE2: everyday med items cost up to ~1,500 (Trauma Kit 1,427, Detox / Decontamination Kit ~1,500); the rare
        /// ones 6,000 and up (Wire Vial 7,600, Personal Shield Generator 25,000, Emergency Life Support 50,000).</summary>
        public const int DefaultRarePrice = 5000;
        public static readonly string[] DefaultRare = { "Eden_EmergencyLifeSupport", "Eden_ImmunityShield", "DrugWire", "DrugIce" };

        public int RarePrice = DefaultRarePrice;
        readonly HashSet<string> rare = new HashSet<string>(DefaultRare, StringComparer.Ordinal);
        readonly HashSet<string> notRare = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>More rare items (comma separated); a leading "!" marks an item as not rare whatever its price.</summary>
        public void Add(string list)
        {
            foreach (var n in (list ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0))
            {
                if (n.StartsWith("!")) { notRare.Add(n.Substring(1)); rare.Remove(n.Substring(1)); }
                else { rare.Add(n); notRare.Remove(n); }
            }
        }

        public bool IsRare(MedItem item) => item != null && !notRare.Contains(item.Name) && (rare.Contains(item.Name) || item.Price > RarePrice);
    }

    /// <summary>Choosing the item to use for the player (game-free, unit-tested).</summary>
    public static class MedChoice
    {
        /// <summary>Healing that counts in a fight: what arrives within this many seconds (slow regeneration doesn't help now).</summary>
        public const double QuickSeconds = 30;
        public const double TargetShare = 0.8, MaxOverheal = 0.3;

        /// <summary>Health the item restores within <see cref="QuickSeconds"/>: instant plus its effect's regeneration.</summary>
        public static double QuickHeal(MedItem item, Afflictions a)
        {
            if (item == null) return 0;
            var heal = item.AddHealth;
            if (item.Buff != null && a.Effects.TryGetValue(item.Buff, out var fx) && fx.HealPerSecond > 0)
                heal += fx.HealPerSecond * Math.Min(fx.Duration > 0 ? fx.Duration : QuickSeconds, QuickSeconds);
            return heal;
        }

        /// <summary>
        /// A medical item (not food or drink): it cures an affliction or its effect restores health, it doesn't take health
        /// and its effect isn't itself an affliction (food poisoning). Food and drinks are only used when named.
        /// </summary>
        public static bool IsMedical(MedItem item, Afflictions a)
        {
            if (item == null || item.AddHealth < 0 || item.AddFood > 0) return false;
            if (item.Buff != null && a.IsAffliction(item.Buff)) return false;
            var buffHeals = item.Buff != null && a.Effects.TryGetValue(item.Buff, out var fx) && fx.RestoresHealth;
            return item.Cures.Count > 0 || buffHeals || item.AddHealth > 0;
        }

        /// <summary>
        /// A cure that heals less than this (within <see cref="QuickSeconds"/>) is no healing item: listed without HP and
        /// never used for health (RE2: Antibiotic Ointment 35; Bandages 101 and the medikits 151+ still count).
        /// </summary>
        public const double MinCureHeal = 75;

        /// <summary>Health that counts for this item as a healing item: 0 for a cure that heals only a little.</summary>
        public static double HealingAmount(MedItem item, Afflictions a)
        {
            var heal = QuickHeal(item, a);
            return item != null && item.Cures.Count > 0 && heal < MinCureHeal ? 0 : heal;
        }

        /// <summary>
        /// For low health: among the carried medical items (not rare), the cheapest that brings health to about 80 %
        /// without overhealing by more than 30 % of the maximum (same price: the smaller heal). Cheapest, not smallest:
        /// a Trauma Kit (151 HP, 1,427) was used instead of a Health Pack (252 HP, 390) and spent its burn cure, which an
        /// ointment does far cheaper. If every item that reaches 80 % overheals more, the biggest below 80 % (when there is
        /// one, else the cheapest that reaches); if none reaches 80 %, the biggest (same heal: the cheaper).
        /// </summary>
        public static MedItem ForHealth(double health, double max, IEnumerable<MedItem> carried, Afflictions a, MedPolicy policy)
        {
            if (max <= 0) return null;
            double Cost(MedItem i) => i.Price <= 0 ? double.MaxValue : i.Price;
            var list = carried.Where(i => IsMedical(i, a) && !policy.IsRare(i) && HealingAmount(i, a) > 0).Distinct()
                .OrderBy(i => QuickHeal(i, a)).ThenBy(Cost).ToList();
            if (list.Count == 0) return null;
            var target = TargetShare * max;
            var reaching = list.Where(i => health + QuickHeal(i, a) >= target).ToList();
            if (reaching.Count == 0) return list.OrderByDescending(i => QuickHeal(i, a)).ThenBy(Cost).First();
            var fine = reaching.Where(i => health + QuickHeal(i, a) - max <= MaxOverheal * max).OrderBy(Cost).ThenBy(i => QuickHeal(i, a)).FirstOrDefault();
            if (fine != null) return fine;
            return list.LastOrDefault(i => health + QuickHeal(i, a) < target) ?? reaching.OrderBy(Cost).First();
        }

        /// <summary>For an affliction: the cheapest carried item that cures it (rare ones only when nothing else does and allowed).</summary>
        public static MedItem ForEffect(string effect, IEnumerable<MedItem> carried, MedPolicy policy, bool allowRare = false) =>
            carried.Where(i => i.Cures.Contains(effect) && (allowRare || !policy.IsRare(i)))
                .OrderBy(i => policy.IsRare(i) ? 1 : 0).ThenBy(i => i.Price <= 0 ? int.MaxValue : i.Price).ThenBy(i => i.Name, StringComparer.Ordinal)
                .FirstOrDefault();
    }
}
