using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Eleon.Modding;

namespace VoxtaBridge
{
    /// <summary>
    /// Ground combat, playfield server part. The mod API's game events (KilledEntity, AttackedEntity, BlockDestroyed)
    /// only reach the playfield server, and their arguments are internal types, so they are read from their
    /// text (<see cref="CombatRules.TryActor"/>). With every snapshot a "VBC:" packet goes to the dedi
    /// (<see cref="CombatService"/>), which knows the fresh player positions, the standings and the POI stats:
    /// <list type="bullet">
    /// <item><c>N TAB entity id TAB class TAB faction group TAB x y z</c>: NPCs and creatures near any player, not known dead;</item>
    /// <item><c>K TAB player id TAB victim id TAB class</c>: kills by players since the last packet;</item>
    /// <item><c>C TAB player id TAB block</c>: cores destroyed by players since the last packet;</item>
    /// <item><c>I TAB player id TAB structure id TAB is POI (1/0) TAB type TAB name</c>: the structure the game reports the
    /// player inside (CurrentStructure);</item>
    /// <item><c>H TAB player id TAB class TAB seconds ago</c>: the last NPC that hit the player (the killer on a death);</item>
    /// <item><c>X …</c>: boss blocks of the POI the player is in (<see cref="WriteBosses"/>);</item>
    /// <item><c>O TAB POI id TAB name TAB owner TAB core type TAB x y z</c>: POIs near the players (owner "group/id"): flagged as
    /// POI by the game or owned by an NPC faction.</item>
    /// </list>
    /// </summary>
    public partial class BridgeMod
    {
        const string CombatPrefix = "VBC:";
        // HoldingItem is not used: it says which item, not whose hand (the dedi takes the weapon being fired instead).
        /// <summary>NPCs further than this from the player's (possibly stale) position are left out of the packet.</summary>
        const float CombatSendMeters = 400;
        const float PoiSendMeters = 2500;

        static readonly HashSet<EntityType> CombatTypes = new HashSet<EntityType>
        {
            EntityType.Animal, EntityType.Cyborg, EntityType.NPCFighter, EntityType.EnemyDrone, EntityType.TroopTransport,
            EntityType.Unknown,
        };

        static readonly object combatLock = new object();
        static bool combatHooked;
        static readonly List<(int player, int victim, string cls)> combatKills = new List<(int, int, string)>();
        static readonly List<(int player, string block)> combatCores = new List<(int, string)>();
        /// <summary>Target entity id → the last NPC class that hit it, and when.</summary>
        static readonly Dictionary<int, (string cls, DateTime at)> combatLastHit = new Dictionary<int, (string, DateTime)>();
        /// <summary>NPCs known dead (killed NPCs stay in the entity list for a minute or two).</summary>
        static readonly HashSet<int> combatDead = new HashSet<int>();
        static readonly Queue<int> combatDeadOrder = new Queue<int>();

        static void CombatHook()
        {
            if (combatHooked) return;
            combatHooked = true;
            api.GameEvent += (type, a1, a2, a3, a4, a5) =>
            {
                try
                {
                    switch (type)
                    {
                        case GameEventType.KilledEntity:
                        {
                            // a1 = killer, a2 = victim ("'ZiraxSentinelLaser', 141028"), a3 = number
                            if (!CombatRules.TryActor(a2?.ToString(), out var cls, out var victim, out var victimStructure) || victimStructure) return;
                            lock (combatLock)
                            {
                                if (combatDead.Add(victim)) combatDeadOrder.Enqueue(victim);
                                while (combatDeadOrder.Count > 2000) combatDead.Remove(combatDeadOrder.Dequeue());
                                if (CombatRules.TryActor(a1?.ToString(), out _, out var killer, out var killerStructure) && !killerStructure)
                                    combatKills.Add((killer, victim, cls));
                                if (combatKills.Count > 500) combatKills.RemoveRange(0, combatKills.Count - 500);
                            }
                            break;
                        }
                        case GameEventType.AttackedEntity:
                        {
                            // a1 = attacker, a2 = target, a3 = damage
                            if (!CombatRules.TryActor(a1?.ToString(), out var cls, out _, out var attackerStructure) || attackerStructure) return;
                            if (!CombatRules.TryActor(a2?.ToString(), out _, out var target, out var targetStructure) || targetStructure) return;
                            lock (combatLock) combatLastHit[target] = (cls, DateTime.UtcNow);
                            break;
                        }
                        case GameEventType.BlockDestroyed:
                        {
                            // a1 = "'<player>', <id>", a3 = "<block type id>/R:…" (see FightTracker)
                            var playerId = a1 is IPlayer p ? p.Id : CombatRules.TryActor(a1?.ToString(), out _, out var pid, out _) ? pid : 0;
                            var bm = LeadingInt.Match(a3?.ToString() ?? "");
                            if (playerId <= 0 || !bm.Success) return;
                            var name = ItemName(int.Parse(bm.Groups[1].Value, CultureInfo.InvariantCulture));
                            if (name == null || !name.StartsWith("Core", StringComparison.Ordinal)) return;
                            lock (combatLock) combatCores.Add((playerId, name));
                            break;
                        }
                    }
                }
                catch (Exception e) { Log($"combat: {type}: {e.Message}"); }
            };
        }

        /// <summary>Every snapshot: the combat packet for this playfield (nothing without players).</summary>
        static void SendCombat(IPlayfield pf)
        {
            var players = pf.Players?.Values.ToList();
            if (players == null || players.Count == 0) return;
            string N(float v) => v.ToString("0.#", CultureInfo.InvariantCulture);
            string Clean(string s) => (s ?? "").Replace('\t', ' ').Replace('\n', ' ');
            var ids = new HashSet<int>(players.Select(p => p.Id));
            var sb = new StringBuilder(CombatPrefix).Append(pf.Name).Append('\n');
            var entities = pf.Entities?.Values.Where(e => e != null).ToList() ?? new List<IEntity>();
            var now = DateTime.UtcNow;

            lock (combatLock)
            {
                foreach (var p in players)
                {
                    sb.Append("P\t").Append(p.Id).Append('\t').Append(N(p.Position.x)).Append(' ').Append(N(p.Position.y)).Append(' ').Append(N(p.Position.z)).Append('\n');
                    // the game's own "inside": CurrentStructure (instant; the box test on the dedi is the fallback)
                    try
                    {
                        // every structure the game puts the player in (the dedi uses POIs, and logs the others once)
                        if (p.CurrentStructure?.Entity is IEntity inside)
                        {
                            sb.Append("I\t").Append(p.Id).Append('\t').Append(inside.Id).Append('\t').Append(inside.IsPoi ? '1' : '0')
                              .Append('\t').Append(inside.Type).Append('\t').Append(Clean(inside.Name)).Append('\n');
                        }
                    }
                    catch { }
                    if (combatLastHit.TryGetValue(p.Id, out var hit))
                        sb.Append("H\t").Append(p.Id).Append('\t').Append(Clean(hit.cls)).Append('\t').Append((long)(now - hit.at).TotalSeconds).Append('\n');
                }
                foreach (var k in combatKills.Where(k => ids.Contains(k.player)))
                    sb.Append("K\t").Append(k.player).Append('\t').Append(k.victim).Append('\t').Append(Clean(k.cls)).Append('\n');
                combatKills.RemoveAll(k => ids.Contains(k.player));
                foreach (var c in combatCores.Where(c => ids.Contains(c.player)))
                    sb.Append("C\t").Append(c.player).Append('\t').Append(Clean(c.block)).Append('\n');
                combatCores.RemoveAll(c => ids.Contains(c.player));
                WriteBosses(sb, pf);
                foreach (var old in combatLastHit.Where(kv => now - kv.Value.at > TimeSpan.FromMinutes(2)).Select(kv => kv.Key).ToList())
                    combatLastHit.Remove(old);

                foreach (var e in entities)
                {
                    try
                    {
                        if (!CombatTypes.Contains(e.Type) || combatDead.Contains(e.Id)) continue;
                        var g = e.Faction.Group;
                        if (g == FactionGroup.Player || g == FactionGroup.Faction) continue;
                        var pos = e.Position;
                        if (!players.Any(p => UnityEngine.Vector3.Distance(pos, p.Position) <= CombatSendMeters)) continue;
                        sb.Append("N\t").Append(e.Id).Append('\t').Append(Clean(e.Name)).Append('\t').Append((int)g).Append('\t')
                          .Append(N(pos.x)).Append(' ').Append(N(pos.y)).Append(' ').Append(N(pos.z)).Append('\n');
                    }
                    catch { }
                }
            }

            foreach (var e in entities)
            {
                try
                {
                    if (e.Type != EntityType.BA && e.Type != EntityType.CV) continue;
                    // POIs: flagged by the game, or owned by an NPC faction (the game doesn't flag every one, e.g. abandoned reactors)
                    var owner = e.Faction.Group;
                    if (!e.IsPoi && (owner == FactionGroup.Player || owner == FactionGroup.Faction)) continue;
                    var pos = e.Position;
                    if (!players.Any(p => UnityEngine.Vector3.Distance(pos, p.Position) <= PoiSendMeters)) continue;
                    var core = CoreType.NoData;
                    try { core = e.Structure?.CoreType ?? CoreType.NoData; } catch { }
                    sb.Append("O\t").Append(e.Id).Append('\t').Append(Clean(e.Name)).Append('\t')
                      .Append((int)e.Faction.Group).Append('/').Append(e.Faction.Id).Append('\t').Append((int)core).Append('\t')
                      .Append(N(pos.x)).Append(' ').Append(N(pos.y)).Append(' ').Append(N(pos.z)).Append('\n');
                }
                catch { }
            }

            if (!SendToDedi(Encoding.UTF8.GetBytes(sb.ToString()), pf.Name))
                Log($"SendToDedicatedServer (combat) returned false for {pf.Name}");
        }
    }
}
