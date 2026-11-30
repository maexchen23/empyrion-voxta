using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Eleon.Modding;
using Mono.Data.Sqlite;

namespace VoxtaBridge
{
    /// <summary>
    /// Ground combat, dedi part. Takes the playfield servers' combat packets (<see cref="SendCombat"/>) on a worker
    /// thread, with the fresh API1 player positions, and keeps per player:
    /// <list type="bullet">
    /// <item>the sensor sweep: hostile NPCs and creatures alive within <see cref="CombatRules.SweepMeters"/> (standing
    /// below Neutral, or a faction hostile by config; predators count, prey doesn't);</item>
    /// <item>the POI context: the POI the player was last inside (sticky: it stays while they respawn or step outside),
    /// its stats in <see cref="PoiStatsStore"/> (kills by class, time while within 1 km until the core is down, deaths,
    /// shots), and its owner to notice a regenerated POI;</item>
    /// <item>the weapon being fired (the toolbar weapon whose loaded ammo drops, <see cref="FiringTracker"/>) and its ammo.</item>
    /// </list>
    /// /status gets <c>combat.&lt;steamId&gt; = {live, events}</c>; events (big enemy, POI entered / back at / core down,
    /// low ammo) are listed for a minute, each with a new key.
    /// </summary>
    public partial class BridgeMod
    {
        static volatile EnemyClasses enemyClasses;
        static volatile Afflictions afflictions;
        static readonly TimeSpan CombatEventListed = TimeSpan.FromSeconds(60);
        const int PoiMarginBlocks = 5;

        sealed class CombatWatcher
        {
            public string Playfield;
            public DateTime LastTick;
            public PoiRecord Poi;
            public double PoiX, PoiY, PoiZ;
            /// <summary>Further than 1 km from the POI since the last time inside (or never inside yet).</summary>
            public bool Away = true;
            public bool PoiDirty;
            public DateTime PoiSaved;
            public readonly BigEnemyWatch Big = new BigEnemyWatch();
            public readonly AmmoWatch Ammo = new AmmoWatch();
            public Dictionary<int, Dictionary<int, int>> Standings;
            public int FactionKey = -1;
            public DateTime StandingsRead;
            public string LastDeathKiller, LastWhere;
            /// <summary>The player file's last write and the effects read from it.</summary>
            public DateTime PlyWrite;
            public List<ActiveEffect> Effects = new List<ActiveEffect>();
            /// <summary>
            /// When each effect was first seen, while it stays listed in the player file. The file's own elapsed time
            /// can stand still (a Health Pack effect kept at 0/10.1 s for two minutes, an Infected Wound at 0/600 s),
            /// and untimed effects have none, so the time since first seen is the floor.
            /// </summary>
            public readonly Dictionary<string, DateTime> EffectSince = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            public readonly AfflictionWatch Untreated = new AfflictionWatch();
            public readonly BossWatch Bosses = new BossWatch();
            public DateTime BossAsked;
            public DateTime LastDeathAt;
        }

        /// <summary>Per player, from API1 player info (dedi main thread), read by the worker.</summary>
        sealed class CombatInventory
        {
            public ItemStack[] Toolbar, Bag;
            public DateTime At;
            public float Health, HealthMax, Food, FoodMax;
            public int Died = -1;
            public int PendingDeaths;
            public DateTime DeathAt;
            public readonly FiringTracker Firing = new FiringTracker();
            public long PendingShots;
        }

        static readonly Dictionary<int, CombatInventory> combatInventory = new Dictionary<int, CombatInventory>();
        static readonly ConcurrentQueue<string> combatQueue = new ConcurrentQueue<string>();
        static int combatWorking;
        // worker thread only
        static readonly Dictionary<int, CombatWatcher> combatWatchers = new Dictionary<int, CombatWatcher>();
        // shared with the HTTP threads (lock on combatEvents)
        static readonly Dictionary<string, string> combatLive = new Dictionary<string, string>();
        static readonly List<(string steamId, DateTime at, string json)> combatEvents = new List<(string, DateTime, string)>();
        static long combatSeq = DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond;

        static void LoadEnemyClasses(string content, string scenario)
        {
            var classes = new EnemyClasses();
            foreach (var root in new[] { content, scenario })
            {
                if (string.IsNullOrEmpty(root)) continue;
                foreach (var dir in new[] { Path.Combine(root, "Configuration"), Path.Combine(root, "Content", "Configuration") })
                {
                    var f = Path.Combine(dir, "EClassConfig.ecf");
                    if (File.Exists(f)) using (var r = new StreamReader(f)) classes.Load(r);
                }
            }
            classes.AddNotable(config?.NotableEnemies);
            enemyClasses = classes;
            Log($"enemy classes: {classes.Count}");

            var aff = new Afflictions();
            foreach (var root in new[] { content, scenario })
            {
                if (string.IsNullOrEmpty(root)) continue;
                foreach (var dir in new[] { Path.Combine(root, "Configuration"), Path.Combine(root, "Content", "Configuration") })
                {
                    var fx = Path.Combine(dir, "StatusEffects.ecf");
                    if (File.Exists(fx)) using (var r = new StreamReader(fx)) aff.LoadEffects(r);
                    var it = Path.Combine(dir, "ItemsConfig.ecf");
                    if (File.Exists(it)) using (var r = new StreamReader(it)) aff.LoadItems(r);
                }
            }
            afflictions = aff;
            Log($"afflictions: {aff.Effects.Count} status effects, {aff.Items.Count()} items that treat them");
        }

        /// <summary>Dedi main thread, every API1 player info (about once a second): deaths, inventory, shots.</summary>
        static void CombatPlayerInfo(PlayerInfo pi)
        {
            lock (combatInventory)
            {
                if (!combatInventory.TryGetValue(pi.entityId, out var inv)) combatInventory[pi.entityId] = inv = new CombatInventory();
                if (inv.Died >= 0 && pi.died > inv.Died) { inv.PendingDeaths += pi.died - inv.Died; inv.DeathAt = DateTime.UtcNow; }
                inv.Died = pi.died;
                inv.Toolbar = pi.toolbar;
                inv.Bag = pi.bag;
                inv.At = DateTime.UtcNow;
                inv.Health = pi.health; inv.HealthMax = pi.healthMax; inv.Food = pi.food; inv.FoodMax = pi.foodMax;
                // weapons only: token stacks keep their token id in the ammo field
                var t = gameText;
                if (t != null && pi.toolbar != null)
                    inv.PendingShots += inv.Firing.Look(pi.toolbar
                        .Where(st => ItemName(st.id) is string n && t.AmmoOf(n).Count > 0)
                        .Select(st => ((int)st.slotIdx, st.id, (long)st.ammo)));
            }
        }

        static void ReceiveCombat(string body)
        {
            combatQueue.Enqueue(body);
            if (Interlocked.CompareExchange(ref combatWorking, 1, 0) == 0)
                ThreadPool.QueueUserWorkItem(_ => CombatWork());
        }

        static void CombatWork()
        {
            try
            {
                while (combatQueue.TryDequeue(out var body))
                    try { CheckCombat(body); }
                    catch (Exception e) { Log($"combat: {e.GetType().Name}: {e.Message}"); }
            }
            finally { Interlocked.Exchange(ref combatWorking, 0); }
        }

        static (double x, double y, double z) Vec(string s)
        {
            var p = s.Split(' ');
            return (double.Parse(p[0], CultureInfo.InvariantCulture), double.Parse(p[1], CultureInfo.InvariantCulture), double.Parse(p[2], CultureInfo.InvariantCulture));
        }

        static double Dist((double x, double y, double z) a, double x, double y, double z) =>
            Math.Sqrt((a.x - x) * (a.x - x) + (a.y - y) * (a.y - y) + (a.z - z) * (a.z - z));

        static string EnemyName(string cls) => gameText?.DisplayName(cls) ?? EnemyClasses.Tidy(cls);

        static void CheckCombat(string body)
        {
            var lines = body.Split('\n').Where(l => l.Length > 0).Select(l => l.Split('\t')).ToList();
            if (lines.Count == 0) return;
            var playfield = lines[0][0];
            var idx = traderIndex;
            var classes = enemyClasses;
            var save = SaveGameDir();
            var now = DateTime.UtcNow;

            var npcs = lines.Where(l => l[0] == "N" && l.Length >= 5).Select(l => (id: int.Parse(l[1], CultureInfo.InvariantCulture), cls: l[2],
                group: int.Parse(l[3], CultureInfo.InvariantCulture), pos: Vec(l[4]))).ToList();
            var pois = lines.Where(l => l[0] == "O" && l.Length >= 6).Select(l => (id: long.Parse(l[1], CultureInfo.InvariantCulture), name: l[2],
                owner: l[3], core: int.Parse(l[4], CultureInfo.InvariantCulture), pos: Vec(l[5]))).ToDictionary(p => p.id);

            foreach (var pl in lines.Where(l => l[0] == "P" && l.Length >= 3))
            {
                var id = int.Parse(pl[1], CultureInfo.InvariantCulture);
                DediPlayer player;
                (string pf, DateTime at, double x, double y, double z) fresh;
                bool haveFresh;
                (string pf, DateTime at, List<LiveBox> boxes) bx;
                bool haveBoxes;
                lock (sync)
                {
                    dediPlayers.TryGetValue(id, out player);
                    haveFresh = legacyPos.TryGetValue(id, out fresh);
                    haveBoxes = liveBoxes.TryGetValue(id, out bx);
                }
                if (player?.SteamId == null || !player.Online) continue;
                var (x, y, z) = Vec(pl[2]);
                if (haveFresh && fresh.pf == playfield && now - fresh.at < TimeSpan.FromSeconds(10)) (x, y, z) = (fresh.x, fresh.y, fresh.z);

                if (!combatWatchers.TryGetValue(id, out var w) || w.Playfield != playfield)
                {
                    if (w?.Poi != null) SavePoi(w, now, force: true);
                    combatWatchers[id] = w = new CombatWatcher { Playfield = playfield, LastTick = now };
                }
                var dt = (now - w.LastTick).TotalSeconds;
                w.LastTick = now;
                var events = new List<string>();

                // standings of the player's faction with the NPC factions (game.dat), every half minute
                if (idx != null && save != null && now - w.StandingsRead > TimeSpan.FromSeconds(30))
                {
                    w.StandingsRead = now;
                    try
                    {
                        ReadPlayerTradeData(Path.Combine(save, "global.db"), id, playfield, out var fg, out var fi, out _, out _, out _, new List<KnownPoi>());
                        w.FactionKey = fg == 0 ? fi : -1;
                        var dat = Path.Combine(save, "game.dat");
                        if (File.Exists(dat)) w.Standings = TraderIndex.ReadStandings(File.ReadAllBytes(dat), idx.IsNpcFaction);
                    }
                    catch (Exception e) { Log($"combat: standings: {e.Message}"); }
                }

                // ----- sensor sweep and big enemies
                var hostiles = new List<(int id, string cls, string name, double d, bool big)>();
                foreach (var n in npcs)
                {
                    if (EnemyClasses.IsCorpse(n.cls)) continue;
                    var d = Dist(n.pos, x, y, z);
                    if (d > CombatRules.SweepMeters) continue;
                    var hostile = n.group == (int)FactionGroup.Predator ||
                                  (n.group != (int)FactionGroup.Prey && idx != null && idx.IsHostile(w.Standings, w.FactionKey, idx.Faction(n.group)));
                    if (hostile) hostiles.Add((n.id, n.cls, EnemyName(n.cls), d, classes?.IsBig(n.cls) == true));
                }
                var bigNew = w.Big.Fresh(hostiles, h => h.id, h => h.big);
                if (bigNew.Count > 0)
                {
                    var j = new Json().Obj().Prop("key", (++combatSeq).ToString(CultureInfo.InvariantCulture)).Prop("kind", "big_enemy")
                        .Prop("nearest", Math.Round(bigNew.Min(b => b.d))).Key("enemies").Arr();
                    foreach (var g in bigNew.GroupBy(b => b.name)) j.Obj().Prop("name", g.Key).Prop("count", g.Count()).EndObj();
                    events.Add(j.EndArr().EndObj().ToString());
                    Log($"combat: {player.Name}: big enemies {string.Join(", ", bigNew.Select(b => $"{b.cls} {Math.Round(b.d)} m"))}");
                }

                // ----- API1 side: deaths, shots, inventory
                int deaths = 0, held = -1;
                long shots = 0;
                ItemStack[] toolbar = null, bag = null;
                float health = 0, healthMax = 0;
                lock (combatInventory)
                {
                    if (combatInventory.TryGetValue(id, out var inv))
                    {
                        if (now - inv.At < TimeSpan.FromSeconds(10)) { health = inv.Health; healthMax = inv.HealthMax; }
                        held = inv.Firing.Weapon ?? -1;
                        deaths = inv.PendingDeaths; inv.PendingDeaths = 0;
                        shots = inv.PendingShots; inv.PendingShots = 0;
                        if (now - inv.At < TimeSpan.FromSeconds(10)) { toolbar = inv.Toolbar; bag = inv.Bag; }
                    }
                }
                if (deaths > 0)
                {
                    var hit = lines.FirstOrDefault(l => l[0] == "H" && l.Length >= 4 && l[1] == pl[1]);
                    w.LastDeathKiller = hit != null && long.TryParse(hit[3], out var ago) && ago <= CombatRules.KillerWindow.TotalSeconds ? EnemyName(hit[2]) : null;
                    w.LastDeathAt = now;
                    Log($"combat: {player.Name} died{(w.LastDeathKiller != null ? $", killed by {w.LastDeathKiller}" : "")}");
                }

                // ----- POI context
                long inside = 0;
                var insideLine = lines.FirstOrDefault(l => l[0] == "I" && l.Length >= 3 && l[1] == pl[1]);
                if (insideLine != null && long.TryParse(insideLine[2], out var reported) && pois.ContainsKey(reported)) inside = reported;
                // the game puts the player in another structure (their ship parked at the POI): that wins over the POI's box
                else if (insideLine == null && haveBoxes && bx.pf == playfield && now - bx.at < TimeSpan.FromSeconds(15))
                    inside = bx.boxes.Where(b => pois.ContainsKey(b.Id) && b.Contains(x, y, z, PoiMarginBlocks)).OrderBy(b => b.Volume).Select(b => (long)b.Id).FirstOrDefault();
                if (inside != 0 && inside != w.Poi?.PoiId)
                {
                    if (w.Poi != null) SavePoi(w, now, force: true);
                    w.Poi = LoadPoi(inside, id, playfield, pois[inside].name, save, now);
                    w.Away = true;
                }
                // which structure the player is in, logged when it changes (to check the POI detection)
                var where = inside != 0 ? $"POI {pois[inside].name} ({inside})"
                    : insideLine != null && insideLine.Length >= 6 ? $"{insideLine[5]} ({insideLine[2]}, {insideLine[4]}, IsPoi {insideLine[3]}, not a POI here)"
                    : "no structure";
                if (where != w.LastWhere)
                {
                    w.LastWhere = where;
                    Log($"combat: {player.Name} on {playfield}: {where}; {pois.Count} POIs within 2.5 km, {hostiles.Count} hostiles on the sweep");
                }
                double? poiDistance = null;
                var bossLive = new List<(string name, int percent)>();
                if (w.Poi is PoiRecord rec)
                {
                    // a POI with boss blocks (prefab header): ask the playfield server to find them, once per POI and minute
                    if (rec.Prefab != null && idx?.Facts(rec.Prefab)?.BossBlocks is { Count: > 0 } bossNames && now - w.BossAsked > TimeSpan.FromMinutes(1)
                        && !lines.Any(l => l[0] == "X" && l.Length >= 2 && l[1] == rec.PoiId.ToString(CultureInfo.InvariantCulture)))
                    {
                        w.BossAsked = now;
                        SendToPf(playfield, System.Text.Encoding.UTF8.GetBytes(BossScanPrefix + rec.PoiId.ToString(CultureInfo.InvariantCulture) + "\t" + string.Join(",", bossNames)));
                    }
                    var coreGone = false;
                    if (pois.TryGetValue(rec.PoiId, out var o))
                    {
                        (w.PoiX, w.PoiY, w.PoiZ) = o.pos;
                        if (o.core >= 0)
                        {
                            var hasCore = o.core != (int)CoreType.None;
                            var owner = new PoiOwner { Original = rec.Owner, LostCore = rec.LostCore };
                            if (owner.Update(o.owner, hasCore))
                            {
                                Log($"combat: {rec.Name} ({rec.PoiId}) is back with its owner: new stats for {player.Name}");
                                w.Poi = rec = rec.NextGeneration(now);
                                w.Away = true;
                            }
                            if (rec.Owner != owner.Original || rec.LostCore != owner.LostCore) w.PoiDirty = true;
                            rec.Owner = owner.Original;
                            rec.LostCore = owner.LostCore;
                            coreGone = !hasCore && rec.Owner != null;
                        }
                    }
                    var d = Dist((w.PoiX, w.PoiY, w.PoiZ), x, y, z);
                    poiDistance = d;
                    var near = d <= CombatRules.AwayMeters;

                    if (inside == rec.PoiId)
                    {
                        if (!rec.Introduced) { rec.Introduced = true; w.PoiDirty = true; events.Add(PoiEntered(rec, pois, idx, save, playfield)); }
                        // back at a place fought in before (a trading station visited again is no news)
                        else if (w.Away && (rec.KillCount > 0 || rec.Deaths > 0)) events.Add(PoiBack(rec));
                        w.Away = false;
                    }
                    if (!near) w.Away = true;

                    if (rec.Introduced && near)
                    {
                        var clock = new PoiClock { Seconds = rec.TimeS };
                        clock.Tick(dt, d, rec.CoreDown);
                        if (clock.Seconds != rec.TimeS) { rec.TimeS = clock.Seconds; w.PoiDirty = true; }
                        foreach (var k in lines.Where(l => l[0] == "K" && l.Length >= 4 && l[1] == pl[1]))
                        {
                            rec.Kills.TryGetValue(k[3], out var n);
                            rec.Kills[k[3]] = n + 1;
                            w.PoiDirty = true;
                        }
                        if (deaths > 0) { rec.Deaths += deaths; w.PoiDirty = true; }
                        if (shots > 0) { rec.Shots += shots; w.PoiDirty = true; }
                        // the core: gone from the POI (seen by its core type), or a core block the player destroyed nearby
                        if (!rec.CoreDown && (coreGone || lines.Any(l => l[0] == "C" && l.Length >= 3 && l[1] == pl[1])))
                            events.Add(CoreDown(w, rec, player));
                    }
                    // boss blocks of this POI: the fight's start and half HP (spoken), the HP in the live state
                    foreach (var bl in lines.Where(l => l[0] == "X" && l.Length >= 6 && l[1] == rec.PoiId.ToString(CultureInfo.InvariantCulture)))
                    {
                        if (!long.TryParse(bl[3], out var dmg) || !long.TryParse(bl[4], out var hp) || hp <= 0) continue;
                        var bossName = gameText?.DisplayName(bl[2]) ?? EnemyClasses.Tidy(bl[2]);
                        var pct = BossWatch.Percent(dmg, hp);
                        var bossKey = rec.PoiId + "@" + bl[5];
                        var stage = w.Bosses.Look(bossKey, dmg, hp);
                        if (w.Bosses.IsProp(bossKey)) continue; // built in almost destroyed: a scripted prop, no fight
                        bossLive.Add((bossName, pct));
                        if (stage != null)
                        {
                            events.Add(new Json().Obj().Prop("key", (++combatSeq).ToString(CultureInfo.InvariantCulture)).Prop("kind", "boss_fight")
                                .Prop("stage", stage).Prop("boss", bossName).Prop("percent", pct).Prop("poi", rec.Name).EndObj().ToString());
                            Log($"combat: {player.Name}: boss {bl[2]} in {rec.Name} {stage} ({pct} %)");
                        }
                    }
                    if (w.PoiDirty) rec.LastUtc = now;
                    SavePoi(w, now, force: events.Count > 0);
                }

                // ----- held weapon, ammo
                string heldJson = null;
                var t = gameText;
                if (held >= 0 && t != null && toolbar != null && ItemName(held) is string weapon && t.AmmoOf(weapon) is { Count: > 0 } ammoTypes)
                {
                    long loaded = toolbar.Where(s => s.id == held).Select(s => (long)s.ammo).FirstOrDefault();
                    long rounds = loaded;
                    var magazine = 0;
                    var wholeMagazine = false; // one ammo item refills the whole magazine (energy weapons)
                    foreach (var a in ammoTypes)
                    {
                        var (mag, single) = t.Magazine(weapon, a);
                        if (magazine == 0) { magazine = mag; wholeMagazine = single; }
                        long count = toolbar.Concat(bag ?? new ItemStack[0]).Where(s => ItemName(s.id) == a).Sum(s => (long)s.count);
                        rounds += single ? count * mag : count;
                    }
                    var ammoNames = string.Join(" or ", ammoTypes.Select(a => t.DisplayName(a) ?? a));
                    var weaponName = t.DisplayName(weapon) ?? weapon;
                    heldJson = new Json().Obj().Prop("name", weaponName).Prop("loaded", loaded).Prop("rounds", rounds)
                        .Prop("magazine", magazine).Prop("ammo", ammoNames).EndObj().ToString();
                    if (w.Ammo.Check(weapon, rounds, magazine))
                    {
                        events.Add(new Json().Obj().Prop("key", (++combatSeq).ToString(CultureInfo.InvariantCulture)).Prop("kind", "low_ammo")
                            .Prop("weapon", weaponName).Prop("rounds", rounds).Prop("magazine", magazine).Prop("ammo", ammoNames)
                            .Prop("perMagazine", wholeMagazine ? true : (bool?)null).EndObj().ToString());
                        Log($"combat: {player.Name}: low ammo, {weaponName} {rounds} rounds (magazine {magazine})");
                    }
                }
                else if (held >= 0 && ItemName(held) is string item)
                    heldJson = new Json().Obj().Prop("name", t?.DisplayName(item) ?? item).EndObj().ToString();

                // ----- status effects (the player file) and afflictions
                string conditionsJson = null, medsJson = null;
                var healing = false;
                var aff = afflictions;
                if (aff != null && save != null)
                {
                    try
                    {
                        var ply = Path.Combine(save, "Players", player.SteamId + ".ply");
                        var write = File.Exists(ply) ? File.GetLastWriteTimeUtc(ply) : default;
                        if (write != default && write != w.PlyWrite)
                        {
                            w.PlyWrite = write;
                            var before = string.Join(",", w.Effects.Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal));
                            w.Effects = PlayerEffects.Newest(PlayerEffects.Parse(File.ReadAllBytes(ply), aff.Effects));
                            // logged when the set of effects changes (the game rewrites the file every few seconds)
                            if (string.Join(",", w.Effects.Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal)) != before)
                                Log($"combat: {player.Name}: effects {(w.Effects.Count == 0 ? "none" : string.Join(", ", w.Effects.Select(e => $"{e.Name} {Math.Round(e.Elapsed)}/{e.Duration} s")))}");
                        }
                    }
                    catch (Exception e) { Log($"combat: player file: {e.Message}"); }
                    var sinceWrite = Math.Max(0, (now - w.PlyWrite).TotalSeconds);
                    var carried = new HashSet<string>((toolbar ?? new ItemStack[0]).Concat(bag ?? new ItemStack[0]).Where(st => st.count > 0)
                        .Select(st => ItemName(st.id)).Where(n => n != null), StringComparer.Ordinal);
                    var active = new List<string>();
                    var cj = new Json().Arr();
                    foreach (var k in w.EffectSince.Keys.Where(k => !w.Effects.Any(e => e.Name == k)).ToList()) w.EffectSince.Remove(k);
                    foreach (var e in w.Effects.Where(e => !w.EffectSince.ContainsKey(e.Name)))
                        w.EffectSince[e.Name] = now - TimeSpan.FromSeconds(Math.Max(0, e.Elapsed + sinceWrite));
                    foreach (var e in w.Effects)
                    {
                        var seen = (now - w.EffectSince[e.Name]).TotalSeconds;
                        double elapsed;
                        if (e.Untimed) elapsed = seen; // lasts until cured or its cause is gone
                        else
                        {
                            elapsed = Math.Min(e.Duration, Math.Max(e.Elapsed + sinceWrite, seen));
                            if (elapsed >= e.Duration) continue; // ran out (also a stale entry the file keeps at the same time)
                        }
                        aff.Effects.TryGetValue(e.Name, out var def);
                        if (def?.Healing == true) healing = true;
                        if (!aff.IsAffliction(e.Name)) continue;
                        active.Add(e.Name);
                        var cures = aff.CuresFor(e.Name);
                        var cure = cures.FirstOrDefault();
                        var carriedCure = cures.FirstOrDefault(c => carried.Contains(c.Name));
                        var name = gameText?.DisplayName(e.Name) ?? EnemyClasses.Tidy(e.Name);
                        var worsens = def?.OnExpired != null ? gameText?.DisplayName(def.OnExpired) ?? EnemyClasses.Tidy(def.OnExpired) : null;
                        string ItemLabel(MedItem m) => m == null ? null : gameText?.DisplayName(m.Name) ?? m.Name;
                        cj.Obj().Prop("id", e.Name).Prop("name", name).Prop("leftS", e.Untimed ? (long?)null : (long)(e.Duration - elapsed)).Prop("untimed", e.Untimed ? true : (bool?)null).Prop("elapsedS", (long)elapsed)
                            .Prop("worsens", worsens).Prop("cure", ItemLabel(cure)).Prop("cureItem", cure?.Name).Prop("carried", ItemLabel(carriedCure)).EndObj();
                        // untreated: running for 1 min (the character offers to treat it, cure carried or not; only with a fresh inventory)
                        if (toolbar != null && w.Untreated.Due(e.Name, elapsed))
                        {
                            var key = (++combatSeq).ToString(CultureInfo.InvariantCulture);
                            var leftS = e.Untimed ? (long?)null : (long)(e.Duration - elapsed);
                            var eases = ItemLabel(aff.EasersFor(e.Name).FirstOrDefault(m => carried.Contains(m.Name)));
                            string Untreated(MedItem aboard, (int count, string where) stock) =>
                                new Json().Obj().Prop("key", key).Prop("kind", "affliction_untreated")
                                    .Prop("name", name).Prop("leftS", leftS).Prop("untimed", leftS == null ? true : (bool?)null).Prop("worsens", worsens)
                                    .Prop("cure", ItemLabel(cure)).Prop("cureItem", cure?.Name).Prop("carried", ItemLabel(carriedCure))
                                    .Prop("aboardChecked", carriedCure == null && cure != null ? true : (bool?)null)
                                    .Prop("aboard", ItemLabel(aboard)).Prop("aboardCount", aboard != null ? stock.count : (long?)null)
                                    .Prop("aboardWhere", aboard != null ? stock.where : null)
                                    .Prop("eases", eases).EndObj().ToString();
                            Log($"combat: {player.Name}: untreated {e.Name} ({Math.Round(elapsed)} s), cure {cure?.Name ?? "none"}, carried {carriedCure?.Name ?? "none"}");
                            if (carriedCure != null || cure == null) events.Add(Untreated(null, default));
                            else
                            {
                                // no cure carried: look in the ship's containers first, so the character doesn't send the player shopping
                                var cureList = aff.CuresFor(e.Name).Where(m => !Policy().IsRare(m)).ToList();
                                var who = player;
                                ThreadPool.QueueUserWorkItem(_ =>
                                {
                                    var stock = StockInReach(who.SteamId, cureList.Select(m => m.Name));
                                    var aboard = cureList.FirstOrDefault(m => stock.ContainsKey(m.Name)); // cheapest first (CuresFor's order)
                                    Log($"combat: {who.Name}: cure aboard for {e.Name}: {(aboard != null ? $"{aboard.Name} x{stock[aboard.Name].count} in {stock[aboard.Name].where}" : "none")}");
                                    lock (combatEvents) combatEvents.Add((who.SteamId, DateTime.UtcNow, Untreated(aboard, aboard != null ? stock[aboard.Name] : default)));
                                });
                            }
                        }
                    }
                    // forget only effects gone from the file: one past its time but still listed must not count as new again
                    w.Untreated.Keep(w.Effects.Select(e => e.Name));
                    conditionsJson = cj.EndArr().ToString();
                    if (toolbar != null)
                    {
                        MedLook(player, health, healthMax, healing, active, carried, now, events);
                        // the medical items carried (the character offers to use them; anything else needs a transfer first)
                        var counts = (toolbar ?? new ItemStack[0]).Concat(bag ?? new ItemStack[0]).Where(st => st.count > 0)
                            .GroupBy(st => ItemName(st.id)).Where(g => g.Key != null && MedChoice.IsMedical(aff.Item(g.Key), aff))
                            .Select(g => (name: g.Key, count: g.Sum(st => st.count))).OrderBy(x => x.name, StringComparer.Ordinal).ToList();
                        var policy = Policy();
                        var mj = new Json().Arr();
                        foreach (var (name, count) in counts)
                            mj.Obj().Prop("name", gameText?.DisplayName(name) ?? name).Prop("count", count).Prop("heals", (long)Math.Round(MedChoice.HealingAmount(aff.Item(name), aff)))
                              .Prop("rare", policy.IsRare(aff.Item(name))).EndObj();
                        medsJson = mj.EndArr().ToString();
                    }
                }

                // ----- live state for /status
                var live = new Json().Obj().Key("sweep").Arr();
                foreach (var g in hostiles.GroupBy(h => h.name).OrderBy(g => g.Min(h => h.d)))
                    live.Obj().Prop("name", g.Key).Prop("count", g.Count()).Prop("nearest", Math.Round(g.Min(h => h.d))).Prop("big", g.Any(h => h.big)).EndObj();
                live.EndArr();
                if (heldJson != null) live.Key("held").Raw(heldJson);
                if (w.Poi is PoiRecord r2 && r2.Introduced && (r2.KillCount > 0 || r2.Deaths > 0 || r2.CoreDown)) live.Key("poi").Raw(PoiJson(r2, poiDistance, inside == r2.PoiId));
                if (bossLive.Count > 0)
                {
                    live.Key("bosses").Arr();
                    foreach (var (name, pct) in bossLive) live.Obj().Prop("name", name).Prop("percent", pct).EndObj();
                    live.EndArr();
                }
                if (conditionsJson != null) live.Key("conditions").Raw(conditionsJson).Prop("healing", healing);
                if (medsJson != null) live.Key("meds").Raw(medsJson);
                if (healthMax > 0 && AutoHealFor(player.SteamId) is var ah && ah.on) live.Prop("autoHealAt", ah.threshold);
                if (w.LastDeathAt != default && now - w.LastDeathAt < TimeSpan.FromMinutes(5))
                    live.Key("lastDeath").Obj().Prop("killer", w.LastDeathKiller).Prop("agoS", (long)(now - w.LastDeathAt).TotalSeconds).EndObj();
                var liveJson = live.EndObj().ToString();
                lock (combatEvents)
                {
                    combatLive[player.SteamId] = liveJson;
                    foreach (var e in events) combatEvents.Add((player.SteamId, now, e));
                }
            }
        }

        static PoiRecord LoadPoi(long poiId, int player, string playfield, string name, string save, DateTime now)
        {
            PoiRecord rec = null;
            try { rec = PoiStatsStore.Read(SizeDb, poiId, player); }
            catch (Exception e) { Log($"combat: poi stats read: {e.Message}"); }
            if (rec == null)
            {
                rec = new PoiRecord { PoiId = poiId, Player = player, Name = name, Playfield = playfield, FirstUtc = now, LastUtc = now };
                try
                {
                    if (save != null)
                        using (var c = new SqliteConnection($"Data Source={Path.Combine(save, "global.db")};Read Only=True;"))
                        {
                            c.Open();
                            using (var q = c.CreateCommand())
                            {
                                q.CommandText = "SELECT bpname FROM Structures WHERE entityid = @id";
                                q.Parameters.AddWithValue("@id", poiId);
                                rec.Prefab = q.ExecuteScalar() as string;
                            }
                        }
                }
                catch (Exception e) { Log($"combat: poi prefab: {e.Message}"); }
            }
            rec.Name = name;
            return rec;
        }

        static void SavePoi(CombatWatcher w, DateTime now, bool force)
        {
            if (w.Poi == null || !w.PoiDirty || (!force && now - w.PoiSaved < TimeSpan.FromSeconds(10))) return;
            try { PoiStatsStore.Write(SizeDb, w.Poi); w.PoiDirty = false; w.PoiSaved = now; }
            catch (Exception e) { Log($"combat: poi stats write: {e.Message}"); }
        }

        /// <summary>The POI's kills grouped by display name: name, count, big.</summary>
        static List<(string name, int count, bool big)> KillsByName(PoiRecord rec) =>
            rec.Kills.GroupBy(kv => EnemyName(kv.Key))
                .Select(g => (g.Key, g.Sum(kv => kv.Value), g.Any(kv => enemyClasses?.IsBig(kv.Key) == true)))
                .OrderByDescending(x => x.Item2).ToList();

        static string PoiJson(PoiRecord rec, double? distance, bool inside)
        {
            var j = new Json().Obj().Prop("name", rec.Name).Prop("inside", inside).Prop("kills", rec.KillCount)
                .Prop("timeS", (long)rec.TimeS).Prop("deaths", rec.Deaths).Prop("shots", rec.Shots).Prop("coreDown", rec.CoreDown);
            if (distance is double d) j.Prop("distance", Math.Round(d));
            j.Key("byType").Arr();
            foreach (var (name, count, big) in KillsByName(rec)) j.Obj().Prop("name", name).Prop("count", count).Prop("big", big).EndObj();
            return j.EndArr().EndObj().ToString();
        }

        static string PoiEntered(PoiRecord rec, Dictionary<long, (long id, string name, string owner, int core, (double, double, double) pos)> pois,
            TraderIndex idx, string save, string playfield)
        {
            string faction = null, lore = null, terminal = null;
            if (pois.TryGetValue(rec.PoiId, out var o) && int.TryParse(o.owner.Split('/')[0], out var g)) faction = idx?.Faction(g)?.Label;
            var terms = poiTerminals;
            var init = rec.Prefab != null ? idx?.Facts(rec.Prefab)?.PoiDialogue : null;
            if (terms != null && init != null)
            {
                var pages = terms.Pages(init, 2500);
                if (pages.Count > 0)
                {
                    lore = string.Join("\n", pages.Select(p => p.Text));
                    terminal = terms.TerminalName(init);
                }
            }
            Log($"combat: entered POI {rec.Name} ({rec.PoiId}, {rec.Prefab ?? "?"}) on {playfield}{(lore != null ? ", with terminal text" : "")}");
            var j = new Json().Obj().Prop("key", (++combatSeq).ToString(CultureInfo.InvariantCulture)).Prop("kind", "poi_entered")
                .Prop("poi", rec.Name).Prop("faction", faction);
            if (lore != null) j.Prop("terminal", terminal).Prop("lore", lore);
            return j.EndObj().ToString();
        }

        static string PoiBack(PoiRecord rec) =>
            new Json().Obj().Prop("key", (++combatSeq).ToString(CultureInfo.InvariantCulture)).Prop("kind", "poi_back")
                .Key("poi").Raw(PoiJson(rec, null, true)).EndObj().ToString();

        static string CoreDown(CombatWatcher w, PoiRecord rec, DediPlayer player)
        {
            rec.CoreDown = true;
            w.PoiDirty = true;
            Log($"combat: {player.Name}: core of {rec.Name} down, {rec.KillCount} kills, {Math.Round(rec.TimeS)} s, {rec.Deaths} deaths, {rec.Shots} shots");
            return new Json().Obj().Prop("key", (++combatSeq).ToString(CultureInfo.InvariantCulture)).Prop("kind", "poi_cleared")
                .Key("poi").Raw(PoiJson(rec, null, false)).EndObj().ToString();
        }

        /// <summary>/status: <c>combat.&lt;steamId&gt; = {live, events}</c>.</summary>
        static void WriteCombat(Json j)
        {
            List<DediPlayer> online;
            lock (sync) online = dediPlayers.Values.Where(x => x.Online && x.SteamId != null).ToList();
            lock (combatEvents)
            {
                combatEvents.RemoveAll(x => DateTime.UtcNow - x.at > CombatEventListed);
                j.Key("combat").Obj();
                foreach (var p in online)
                {
                    if (!combatLive.TryGetValue(p.SteamId, out var live)) continue;
                    j.Key(p.SteamId).Obj().Key("live").Raw(live).Key("events").Arr();
                    foreach (var e in combatEvents.Where(e => e.steamId == p.SteamId)) j.Raw(e.json);
                    j.EndArr().EndObj();
                }
                j.EndObj();
            }
        }
    }
}
