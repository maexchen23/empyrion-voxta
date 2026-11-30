using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Eleon.Modding;

namespace VoxtaBridge
{
    /// <summary>
    /// The character uses an item for the player ("virtual use", like the game's own use): one item leaves the player's
    /// inventory (bag or toolbar only; items elsewhere are transferred first), then what it does is applied: the
    /// afflictions it cures end and its buff starts (the game's status effect command, run by the player's client:
    /// <see cref="GameInternals.SendToClient"/>), its instant health and food are added (API1 <c>PlayerInfoSet</c>).
    /// Eased effects (<c>BuffMod</c>) are not applied.
    ///
    /// POST /use-item: <c>item</c> (a name, also rare ones) or <c>for</c> (an affliction, or "health"); without both: health
    /// when it's below 80 %, else the first affliction. POST /auto-heal: the module's setting (per player or "*"):
    /// at or below the threshold the bridge uses a med item by itself (<see cref="MedChoice.ForHealth"/>), then reports
    /// it as a combat event (<c>auto_heal</c>), or once per low spell that nothing suitable is carried (<c>auto_heal_none</c>).
    /// </summary>
    public partial class BridgeMod
    {
        static readonly TimeSpan AutoHealCooldown = TimeSpan.FromSeconds(20);
        /// <summary>The module repeats its setting; without it for this long, auto-healing is off (Voxta not running).</summary>
        static readonly TimeSpan AutoHealSettingLife = TimeSpan.FromMinutes(10);

        sealed class MedState
        {
            public List<string> Active = new List<string>();
            public bool Healing, Busy, LowWarned;
            public DateTime LastAuto;
            /// <summary>When health last went below the auto-heal threshold (for the timing in the log); default while above.</summary>
            public DateTime LowSince;
            /// <summary>Why the last due heal waited (logged once per reason, to see where the time goes).</summary>
            public string Waiting;
        }

        static readonly Dictionary<string, MedState> medStates = new Dictionary<string, MedState>();
        static readonly Dictionary<string, (bool on, int threshold, DateTime at)> autoHeal = new Dictionary<string, (bool, int, DateTime)>();

        static MedState MedStateOf(string steamId)
        {
            lock (medStates)
            {
                if (!medStates.TryGetValue(steamId, out var st)) medStates[steamId] = st = new MedState();
                return st;
            }
        }

        static MedPolicy Policy()
        {
            var p = new MedPolicy { RarePrice = config?.RareMedPrice ?? MedPolicy.DefaultRarePrice };
            p.Add(config?.RareMedItems);
            return p;
        }

        static string Label(string name) => name == null ? null : gameText?.DisplayName(name) ?? name;

        // ----- HTTP -------------------------------------------------------------------------------

        static (int, string) HandleAutoHeal(string body)
        {
            var f = Form.Parse(body);
            var key = string.IsNullOrWhiteSpace(f.Get("player")) ? "*" : f.Get("player").Trim();
            var on = string.Equals(f.Get("enabled"), "true", StringComparison.OrdinalIgnoreCase) || f.Get("enabled") == "1";
            var threshold = int.TryParse(f.Get("threshold"), out var t) ? Math.Max(5, Math.Min(95, t)) : 50;
            lock (autoHeal)
            {
                var changed = !autoHeal.TryGetValue(key, out var old) || old.on != on || old.threshold != threshold;
                autoHeal[key] = (on, threshold, DateTime.UtcNow);
                if (changed) Log($"auto-heal {key}: {(on ? $"on at {threshold} %" : "off")}");
            }
            return (200, new Json().Obj().Prop("ok", true).Prop("enabled", on).Prop("threshold", threshold)
                .Prop("itemUse", config.ItemUseEnabled).EndObj().ToString());
        }

        static (bool on, int threshold) AutoHealFor(string steamId)
        {
            lock (autoHeal)
            {
                if (!autoHeal.TryGetValue(steamId, out var s) && !autoHeal.TryGetValue("*", out s)) return (false, 0);
                return DateTime.UtcNow - s.at < AutoHealSettingLife ? (s.on, s.threshold) : (false, 0);
            }
        }

        static (int, string) HandleUseItem(string body)
        {
            if (!config.ItemUseEnabled) return (403, Error("Using items for the player is switched off on this server (ItemUseEnabled=false)."));
            if (!Api1Available) return (503, Error("The player inventory can't be changed: API1 is not attached on this server."));
            var f = Form.Parse(body);
            DediPlayer who;
            string why;
            lock (sync) who = PickPlayer(f.Get("player"), out why);
            if (who == null) return (409, Error(why));
            var st = MedStateOf(who.SteamId);
            lock (st) { if (st.Busy) return (409, Error("An item is being used for the player right now; try again in a moment.")); st.Busy = true; }
            try
            {
                var r = UseItem(who, f.Get("item"), f.Get("for"), auto: false);
                Log($"use-item by request for {who.Name}: {(r.Json.Length > 300 ? r.Json.Substring(0, 300) : r.Json)}");
                return (200, r.Json);
            }
            finally { lock (st) st.Busy = false; }
        }

        // ----- using an item ---------------------------------------------------------------------

        sealed class UseResult
        {
            public bool Ok, NoneCarried;
            public string Json, Display;
            public List<string> Cured = new List<string>();
            public double Healed;
            public int HealthBefore, HealthMax;
        }

        static UseResult Fail(string error, bool noneCarried = false, string hint = null)
        {
            var j = new Json().Obj().Prop("ok", false).Prop("error", error);
            if (hint != null) j.Prop("hint", hint);
            return new UseResult { NoneCarried = noneCarried, Json = j.EndObj().ToString() };
        }

        static bool NameMatches(string query, string name)
        {
            var q = query.Trim();
            return string.Equals(q, name, StringComparison.OrdinalIgnoreCase) || string.Equals(q, Label(name), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>HTTP or worker thread (blocks on API1 and the playfield server; never the main thread).</summary>
        static UseResult UseItem(DediPlayer who, string itemQuery, string forWhat, bool auto)
        {
            var aff = afflictions;
            if (aff == null) return Fail("The item and status effect configs are not loaded yet.");
            var inv = GetInventory(who.EntityId, out var err);
            if (inv == null) return Fail(err);
            var bag = ToStacks(inv.bag);
            var toolbar = ToStacks(inv.toolbelt);
            // the game's runtime item ids differ from the ItemsConfig ids in MedItem.Id: keep the inventory's id per item
            var invIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in bag.Concat(toolbar).Where(s => s.Count > 0).Select(s => s.Id).Distinct())
                if (ItemName(id) is string n && !invIds.ContainsKey(n)) invIds[n] = id;
            var carried = invIds.Keys.Select(n => aff.Item(n)).Where(m => m != null).ToList();
            var st = MedStateOf(who.SteamId);
            List<string> active;
            lock (st) active = st.Active.ToList();
            float hp = 0, hpMax = 0, food = 0, foodMax = 0;
            lock (combatInventory)
                if (combatInventory.TryGetValue(who.EntityId, out var ci)) { hp = ci.Health; hpMax = ci.HealthMax; food = ci.Food; foodMax = ci.FoodMax; }
            var policy = Policy();
            const string OnlyFromInventory = "Items are only used from the player's inventory (bag or toolbar): move one there first (empyrion_transfer_items) or craft it.";

            MedItem item;
            if (!string.IsNullOrWhiteSpace(itemQuery))
            {
                // named: whatever it is (also rare items and food), if the player carries it
                item = carried.FirstOrDefault(m => NameMatches(itemQuery, m.Name));
                if (item == null)
                {
                    var known = aff.Items.FirstOrDefault(m => NameMatches(itemQuery, m.Name));
                    return Fail(known == null ? $"'{itemQuery}' is not an item that can be used this way (no cure, buff or health/food value)."
                        : $"No {Label(known.Name)} in the player's inventory.", noneCarried: known != null, hint: known != null ? OnlyFromInventory : null);
                }
            }
            else
            {
                var wantHealth = string.Equals(forWhat?.Trim(), "health", StringComparison.OrdinalIgnoreCase)
                                 || (string.IsNullOrWhiteSpace(forWhat) && (hpMax > 0 && hp < MedChoice.TargetShare * hpMax || active.Count == 0));
                if (wantHealth)
                {
                    if (hpMax <= 0) return Fail("The player's health is not known yet.");
                    if (hp >= hpMax) return Fail("The player's health is full.");
                    item = MedChoice.ForHealth(hp, hpMax, carried, aff, policy);
                    if (item == null)
                    {
                        var best = aff.Items.Where(m => MedChoice.IsMedical(m, aff) && !policy.IsRare(m) && MedChoice.HealingAmount(m, aff) > 0)
                            .OrderBy(m => m.Price <= 0 ? int.MaxValue : m.Price).Take(3).Select(m => Label(m.Name)).ToList();
                        return Fail("No suitable healing item in the player's inventory" +
                                    (carried.Any(policy.IsRare) ? " (only rare ones, used only when the player asks for them by name)." : "."),
                            noneCarried: true, hint: OnlyFromInventory + (best.Count > 0 ? " Healing items: " + string.Join(", ", best) + "." : ""));
                    }
                }
                else
                {
                    var effect = string.IsNullOrWhiteSpace(forWhat) ? active.First() : active.FirstOrDefault(e => NameMatches(forWhat, e));
                    if (effect == null)
                        return Fail($"The player doesn't have {forWhat} right now" + (active.Count > 0 ? $" (they have: {string.Join(", ", active.Select(Label))})." : "."));
                    item = MedChoice.ForEffect(effect, carried, policy);
                    if (item == null)
                    {
                        var cure = aff.CuresFor(effect).FirstOrDefault(m => !policy.IsRare(m));
                        var rareCarried = MedChoice.ForEffect(effect, carried, policy, allowRare: true);
                        return Fail($"Nothing in the player's inventory cures {Label(effect)}" +
                                    (rareCarried != null ? $" except {Label(rareCarried.Name)}, a rare item used only when the player asks for it." : "."),
                            noneCarried: true, hint: OnlyFromInventory + (cure != null ? $" {Label(cure.Name)} cures it." : ""));
                    }
                }
            }
            var display = Label(item.Name);

            // 1. one item out of the inventory (the same accepted overwrite risk as transfers, see PlayerInventory.cs)
            var invId = invIds[item.Name];
            var countBefore = CountInInventory(inv, invId);
            var taken = Transfers.TakeFromInventory(bag, toolbar, invId, 1, true, true);
            if (taken.Count == 0) return Fail($"No {display} in the player's inventory.", noneCarried: true, hint: OnlyFromInventory);
            var (setOk, _, setData) = Api1(CmdId.Request_Player_SetInventory, new Inventory(who.EntityId, FromStacks(toolbar), FromStacks(bag)), true);
            if (!setOk) return Fail($"The game refused to change the inventory ({Describe(setData)}); nothing was used.");
            var observed = WaitForCount(who.EntityId, invId, countBefore, countBefore - 1);
            if (observed >= countBefore) return Fail("The inventory did not change; nothing was used.");

            // 2. what the item does
            var r = new UseResult { Ok = true, Display = display, HealthBefore = (int)hp, HealthMax = (int)hpMax };
            var errors = new List<string>();
            void Effect(string command)
            {
                var (code, json, _) = ForwardToPlayfield("status-effect", who.SteamId, ("command", command), ("steam", who.SteamId));
                if (code != 200 || !JsonBool(json, "ok")) errors.Add($"{command}: {JsonString(json, "error") ?? "no answer"}");
            }
            foreach (var e in item.Cures.Where(active.Contains)) { Effect($"se {e} -r"); r.Cured.Add(Label(e)); }
            if (item.Buff != null && aff.Effects.ContainsKey(item.Buff)) Effect($"se {item.Buff}");
            if (item.AddHealth != 0 || item.AddFood != 0)
            {
                var set = new PlayerInfoSet { entityId = who.EntityId };
                if (item.AddHealth != 0 && hpMax > 0) set.health = (int)Math.Max(1, Math.Min(hpMax, hp + item.AddHealth));
                if (item.AddFood != 0 && foodMax > 0) set.food = (int)Math.Max(0, Math.Min(foodMax, food + item.AddFood));
                if (set.health != null || set.food != null) Api1(CmdId.Request_Player_SetPlayerInfo, set, false);
            }
            r.Healed = MedChoice.QuickHeal(item, aff);
            RefreshPlayerInfo(who.EntityId);
            lock (st) foreach (var c in item.Cures) st.Active.Remove(c);

            var j = new Json().Obj().Prop("ok", true).Prop("used", display).Prop("item", item.Name).Prop("auto", auto);
            j.Key("cured").Arr();
            foreach (var c in r.Cured) j.Val(c);
            j.EndArr();
            if (item.Buff != null) j.Prop("effect", Label(item.Buff));
            if (r.Healed > 0) j.Prop("heals", (long)Math.Round(r.Healed));
            if (hpMax > 0) j.Prop("healthBefore", (long)hp).Prop("healthMax", (long)hpMax);
            if (item.Eases.Any(active.Contains)) j.Prop("note", "Its easing effect on " + string.Join(", ", item.Eases.Where(active.Contains).Select(Label)) + " is not applied this way.");
            if (errors.Count > 0) j.Prop("warning", "The item was used, but not every effect could be applied: " + string.Join("; ", errors));
            r.Json = j.EndObj().ToString();
            return r;
        }

        // ----- auto-healing (from the combat worker) ---------------------------------------------

        /// <summary>Combat worker, every look at the player: keep the state for /use-item, and heal when it's due.</summary>
        static void MedLook(DediPlayer player, float hp, float hpMax, bool healing, List<string> activeAfflictions,
            IEnumerable<string> carriedNames, DateTime now, List<string> events)
        {
            var st = MedStateOf(player.SteamId);
            lock (st) { st.Active = activeAfflictions; st.Healing = healing; }
            var (on, threshold) = AutoHealFor(player.SteamId);
            var aff = afflictions;
            if (!on || aff == null || config?.ItemUseEnabled != true || hpMax <= 0 || hp <= 0) return;
            var percent = 100.0 * hp / hpMax;
            lock (st)
            {
                if (percent > threshold + 10) st.LowWarned = false;
                if (percent > threshold) { st.LowSince = default; st.Waiting = null; return; }
                if (st.LowSince == default) st.LowSince = now;
                var wait = healing ? "a healing effect is running" : st.Busy ? "the last use is still running"
                    : now - st.LastAuto < AutoHealCooldown ? $"{AutoHealCooldown.TotalSeconds:F0} s since the last auto-heal" : null;
                if (wait != null)
                {
                    if (wait != st.Waiting) Log($"auto-heal: {player.Name} at {Math.Round(percent)} %, waiting: {wait}");
                    st.Waiting = wait;
                    return;
                }
                st.Waiting = null;
            }
            var carried = carriedNames.Select(aff.Item).Where(m => m != null).ToList();
            if (MedChoice.ForHealth(hp, hpMax, carried, aff, Policy()) == null)
            {
                lock (st) { if (st.LowWarned) return; st.LowWarned = true; }
                var best = aff.Items.Where(m => MedChoice.IsMedical(m, aff) && !Policy().IsRare(m) && MedChoice.HealingAmount(m, aff) > 0)
                    .OrderBy(m => m.Price <= 0 ? int.MaxValue : m.Price).Take(3).Select(m => Label(m.Name)).ToList();
                var rare = carried.Where(Policy().IsRare).Select(m => Label(m.Name)).ToList();
                var key = Interlocked.Increment(ref combatSeq).ToString(CultureInfo.InvariantCulture);
                Log($"auto-heal: {player.Name} at {Math.Round(percent)} %, no healing item carried");
                // look in the ship's containers first: moving one over beats buying or crafting
                var healItems = aff.Items.Where(m => MedChoice.IsMedical(m, aff) && !Policy().IsRare(m) && MedChoice.HealingAmount(m, aff) > 0).ToList();
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    var stock = StockInReach(player.SteamId, healItems.Select(m => m.Name));
                    var aboard = MedChoice.ForHealth(hp, hpMax, healItems.Where(m => stock.ContainsKey(m.Name)), aff, Policy());
                    var j = new Json().Obj().Prop("key", key).Prop("kind", "auto_heal_none").Prop("percent", (long)Math.Round(percent)).Key("items").Arr();
                    foreach (var b in best) j.Val(b);
                    j.EndArr().Key("rare").Arr();
                    foreach (var b in rare) j.Val(b);
                    j.EndArr().Prop("aboardChecked", true);
                    if (aboard != null)
                        j.Prop("aboard", Label(aboard.Name)).Prop("aboardCount", stock[aboard.Name].count).Prop("aboardWhere", stock[aboard.Name].where);
                    Log($"auto-heal: {player.Name}: healing item aboard: {(aboard != null ? $"{aboard.Name} x{stock[aboard.Name].count} in {stock[aboard.Name].where}" : "none")}");
                    lock (combatEvents) combatEvents.Add((player.SteamId, DateTime.UtcNow, j.EndObj().ToString()));
                });
                return;
            }
            DateTime lowSince;
            lock (st) { st.Busy = true; st.LastAuto = now; lowSince = st.LowSince; }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var started = DateTime.UtcNow;
                    var r = UseItem(player, null, "health", auto: true);
                    Log($"auto-heal: {player.Name} at {Math.Round(percent)} % (below {threshold} % for {(now - lowSince).TotalSeconds:F1} s, " +
                        $"use took {(DateTime.UtcNow - started).TotalSeconds:F1} s): {(r.Json.Length > 300 ? r.Json.Substring(0, 300) : r.Json)}");
                    if (!r.Ok) return;
                    var j = new Json().Obj().Prop("key", Interlocked.Increment(ref combatSeq).ToString(CultureInfo.InvariantCulture)).Prop("kind", "auto_heal")
                        .Prop("item", r.Display).Prop("percent", (long)Math.Round(percent)).Prop("heals", (long)Math.Round(r.Healed)).Key("cured").Arr();
                    foreach (var c in r.Cured) j.Val(c);
                    var e = j.EndArr().EndObj().ToString();
                    lock (combatEvents) combatEvents.Add((player.SteamId, DateTime.UtcNow, e));
                }
                catch (Exception ex) { Log($"auto-heal: {ex.GetType().Name}: {ex.Message}"); }
                finally { lock (st) st.Busy = false; }
            });
        }
    }
}
