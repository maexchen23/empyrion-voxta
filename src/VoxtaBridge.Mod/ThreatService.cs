using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Eleon.Modding;
using Mono.Data.Sqlite;

namespace VoxtaBridge
{
    /// <summary>
    /// Turret warnings (<see cref="ThreatRules"/>). The playfield server sends, with every snapshot, where each player
    /// (their ship) is and where the NPC vessels that move are (VBT packets). The dedi checks them on a worker thread
    /// against the hostile armed POIs the player knows (discovered, or close by) from global.db and the prefab index, and
    /// lists new warnings in /status (<c>threats.&lt;steamId&gt;</c>) for half a minute. Hostile drones near a player
    /// are listed the same way (<see cref="DroneRules"/>).
    /// </summary>
    public partial class BridgeMod
    {
        const string ThreatPrefix = "VBT:";
        const double KnownByProximity = 2000;
        static readonly TimeSpan ThreatListed = TimeSpan.FromSeconds(30), ThreatPoiRefresh = TimeSpan.FromSeconds(15);
        static volatile TurretRanges turretRanges;

        // ----- playfield server ---------------------------------------------------------------

        static readonly Dictionary<int, UnityEngine.Vector3> npcSeen = new Dictionary<int, UnityEngine.Vector3>();
        static readonly HashSet<int> npcMoving = new HashSet<int>();

        /// <summary>
        /// "VBT:playfield TAB type", then "P TAB player id TAB x y z TAB piloting", "M TAB entity id TAB x y z" (moving
        /// NPC vessels; unloaded ones are <c>Proxy</c> entities with live positions) and "D TAB faction id TAB x y z"
        /// (drones) lines.
        /// </summary>
        static void SendThreatPositions(IPlayfield pf)
        {
            var players = pf.Players?.Values.ToList();
            if (players == null || players.Count == 0) return;
            string N(float v) => v.ToString("R", CultureInfo.InvariantCulture);
            var sb = new StringBuilder(ThreatPrefix).Append(pf.Name).Append('\t').Append(pf.PlayfieldType).Append('\n');
            foreach (var p in players)
            {
                // piloting: the structure's position is current; the player's own position lags (the dedi's is fresher)
                IEntity ship = null;
                try { if (p.IsPilot) ship = p.CurrentStructure?.Entity; } catch { }
                var pos = ship?.Position ?? p.Position;
                sb.Append("P\t").Append(p.Id).Append('\t').Append(N(pos.x)).Append('\t').Append(N(pos.y)).Append('\t').Append(N(pos.z))
                  .Append('\t').Append(ship != null ? '1' : '0').Append('\n');
            }
            foreach (var e in pf.Entities.Values.ToList())
            {
                try
                {
                    var drone = e.Type == EntityType.EnemyDrone;
                    if (!drone && e.Type != EntityType.CV && e.Type != EntityType.SV && e.Type != EntityType.HV && e.Type != EntityType.Proxy) continue;
                    var group = e.Faction.Group;
                    if (group == FactionGroup.Player || group == FactionGroup.Faction) continue;
                    var pos = e.Position;
                    if (drone)
                    {
                        // NPC factions: the group byte is the Factions.ecf id
                        sb.Append("D\t").Append((int)group).Append('\t').Append(N(pos.x)).Append('\t').Append(N(pos.y)).Append('\t').Append(N(pos.z)).Append('\n');
                        continue;
                    }
                    if (npcSeen.TryGetValue(e.Id, out var before) && UnityEngine.Vector3.Distance(before, pos) > 5) npcMoving.Add(e.Id);
                    npcSeen[e.Id] = pos;
                    if (npcMoving.Contains(e.Id))
                        sb.Append("M\t").Append(e.Id).Append('\t').Append(N(pos.x)).Append('\t').Append(N(pos.y)).Append('\t').Append(N(pos.z)).Append('\n');
                }
                catch { }
            }
            if (!SendToDedi(Encoding.UTF8.GetBytes(sb.ToString()), pf.Name))
                Log($"SendToDedicatedServer (threats) returned false for {pf.Name}");
        }

        // ----- dedi ---------------------------------------------------------------------------

        sealed class ArmedPoi
        {
            public long Id;
            public string Name, Prefab, Faction;
            public double X, Y, Z;
            public bool Discovered;
        }

        sealed class ThreatWatcher
        {
            public string Playfield;
            public readonly Track Player = new Track();
            public readonly ThreatRules Rules = new ThreatRules();
            public List<ArmedPoi> Pois = new List<ArmedPoi>();
            public readonly DroneRules Drones = new DroneRules();
            public Dictionary<int, Dictionary<int, int>> Standings;
            public int FactionKey = -1;
            public DateTime PoisRead;
        }

        static readonly ConcurrentQueue<(DateTime at, string body)> threatQueue = new ConcurrentQueue<(DateTime, string)>();
        static int threatWorking;
        // worker thread only
        static readonly Dictionary<int, ThreatWatcher> threatWatchers = new Dictionary<int, ThreatWatcher>();
        static readonly Dictionary<long, Track> vesselTracks = new Dictionary<long, Track>();
        // shared with the HTTP threads (lock on it)
        static readonly List<(string steamId, DateTime at, string json)> threatList = new List<(string, DateTime, string)>();
        // worker thread only: playfield name → east-west wrap width (0 in space)
        static readonly Dictionary<string, double> wrapWidths = new Dictionary<string, double>();
        static long threatSeq = DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond;

        static void ReceiveThreatPositions(string body)
        {
            threatQueue.Enqueue((DateTime.UtcNow, body));
            if (Interlocked.CompareExchange(ref threatWorking, 1, 0) == 0)
                ThreadPool.QueueUserWorkItem(_ => ThreatWork());
        }

        static void ThreatWork()
        {
            try
            {
                while (threatQueue.TryDequeue(out var item))
                    try { CheckThreats(item.at, item.body); }
                    catch (Exception e) { Log($"threats: {e.GetType().Name}: {e.Message}"); }
            }
            finally { Interlocked.Exchange(ref threatWorking, 0); }
        }

        static void CheckThreats(DateTime at, string body)
        {
            var idx = traderIndex;
            var ranges = turretRanges;
            var save = SaveGameDir();
            if (idx == null || ranges == null || save == null) return;
            var lines = body.Split('\n').Select(l => l.Split('\t')).ToList();
            if (lines[0].Length < 2) return;
            var playfield = lines[0][0];
            var space = lines[0][1] == "Space";
            var t = at.Ticks / (double)TimeSpan.TicksPerSecond;
            var width = space ? 0 : WrapWidth(Path.Combine(save, "global.db"), playfield);

            foreach (var l in lines.Where(l => l[0] == "M" && l.Length >= 5))
            {
                var id = long.Parse(l[1], CultureInfo.InvariantCulture);
                if (!vesselTracks.TryGetValue(id, out var track)) vesselTracks[id] = track = new Track();
                track.Width = width;
                track.Add(t, Num(l[2]), Num(l[3]), Num(l[4]));
            }

            foreach (var l in lines.Where(l => l[0] == "P" && l.Length >= 6))
            {
                var id = int.Parse(l[1], CultureInfo.InvariantCulture);
                DediPlayer player;
                (string pf, DateTime at, double x, double y, double z) fresh;
                bool haveFresh;
                lock (sync)
                {
                    player = dediPlayers.Values.FirstOrDefault(p => p.EntityId == id);
                    haveFresh = legacyPos.TryGetValue(id, out fresh);
                }
                if (player?.SteamId == null) continue;
                if (!threatWatchers.TryGetValue(id, out var w)) threatWatchers[id] = w = new ThreatWatcher();
                if (w.Playfield != playfield)
                {
                    threatWatchers[id] = w = new ThreatWatcher { Playfield = playfield };
                }
                double x = Num(l[2]), y = Num(l[3]), z = Num(l[4]);
                // not piloting: the playfield server's position can be half a minute old, use the dedi's
                if (l[5] == "0" && haveFresh && fresh.pf == playfield && at - fresh.at < TimeSpan.FromSeconds(10))
                    (x, y, z) = (fresh.x, fresh.y, fresh.z);
                w.Player.Width = w.Rules.Width = width;
                w.Player.Add(t, x, y, z);

                if (at - w.PoisRead > ThreatPoiRefresh)
                {
                    w.PoisRead = at;
                    w.Pois = ReadArmedPois(Path.Combine(save, "global.db"), save, idx, ranges, player.EntityId, playfield, space,
                        out w.Standings, out w.FactionKey);
                }

                CheckDrones(w, idx, player, playfield, space, t, lines, x, y, z);

                var threats = new List<Threat>();
                foreach (var p in w.Pois)
                {
                    var c = new Threat { Id = p.Id, Name = p.Name, Faction = p.Faction, X = p.X, Y = p.Y, Z = p.Z };
                    if (vesselTracks.TryGetValue(p.Id, out var v) && t - v.Last.t < 10)
                    {
                        (_, c.X, c.Y, c.Z) = v.Last;
                        (c.Vx, c.Vy, c.Vz) = v.Velocity();
                        c.Vessel = true;
                    }
                    if (!p.Discovered && Math.Sqrt(Sq(WorldWrap.Delta(c.X - x, width)) + Sq(c.Y - y) + Sq(c.Z - z)) > KnownByProximity) continue;
                    var facts = idx.Facts(p.Prefab);
                    c.Range = ranges.Longest(facts?.TurretBlocks, space) ?? 0;
                    // the control panel's turret group; without one, the number of turret types
                    c.Turrets = facts == null ? 0 : facts.Turrets >= 0 ? facts.Turrets : facts.TurretBlocks.Count(n => ranges.Of(n, space) > 0);
                    if (c.Range > 0) threats.Add(c);
                }

                foreach (var warning in w.Rules.Check(w.Player, threats, !space))
                {
                    var lead = warning.Lead;
                    var j = new Json().Obj().Prop("key", (++threatSeq).ToString(CultureInfo.InvariantCulture)).Prop("name", lead.Name)
                        .Prop("faction", lead.Faction).Prop("vessel", lead.Vessel).Prop("distance", Math.Round(warning.Distance))
                        .Prop("range", Math.Round(warning.Range)).Prop("etaS", Math.Round(warning.EtaSeconds)).Prop("others", warning.Others);
                    lock (threatList) threatList.Add((player.SteamId, DateTime.UtcNow, j.EndObj().ToString()));
                    var (sx, sy, sz) = w.Player.Velocity();
                    Log($"threats: {player.Name} on {playfield}: {lead.Name} ({lead.Faction}, id {lead.Id}) {Math.Round(warning.Distance)} m, " +
                        $"range {warning.Range} m, turrets {lead.Turrets}, eta {Math.Round(warning.EtaSeconds)} s, +{warning.Others} near it, " +
                        $"player speed {Math.Round(Math.Sqrt(sx * sx + sy * sy + sz * sz))} m/s");
                }
            }
        }

        /// <summary>The planet's wrap width; 0 (and asked again next time) while global.db doesn't list the playfield.</summary>
        static double WrapWidth(string db, string playfield)
        {
            if (wrapWidths.TryGetValue(playfield, out var width)) return width;
            using (var c = new SqliteConnection($"Data Source={db};Read Only=True;"))
            {
                c.Open();
                using (var q = c.CreateCommand())
                {
                    q.CommandText = "SELECT planetsize FROM Playfields WHERE name = @pf LIMIT 1";
                    q.Parameters.AddWithValue("@pf", playfield);
                    var size = q.ExecuteScalar();
                    if (size == null || size is DBNull) return 0;
                    return wrapWidths[playfield] = WorldWrap.Width(Convert.ToInt32(size));
                }
            }
        }

        static void CheckDrones(ThreatWatcher w, TraderIndex idx, DediPlayer player, string playfield, bool space, double t,
            List<string[]> lines, double x, double y, double z)
        {
            var near = new List<(FactionDef faction, double distance)>();
            foreach (var l in lines.Where(l => l[0] == "D" && l.Length >= 5))
            {
                var faction = idx.Faction(int.Parse(l[1], CultureInfo.InvariantCulture));
                if (!idx.IsHostile(w.Standings, w.FactionKey, faction)) continue;
                var d = Math.Sqrt(Sq(WorldWrap.Delta(Num(l[2]) - x, w.Rules.Width)) + Sq(Num(l[3]) - y) + Sq(Num(l[4]) - z));
                if (d <= (space ? DroneRules.SpaceRange : DroneRules.PlanetRange)) near.Add((faction, d));
            }
            if (!(w.Drones.Check(t, near.Count) is int count)) return;
            var nearest = near.OrderBy(n => n.distance).First();
            var j = new Json().Obj().Prop("key", (++threatSeq).ToString(CultureInfo.InvariantCulture))
                .Prop("drones", count).Prop("faction", nearest.faction.Label).Prop("distance", Math.Round(nearest.distance));
            lock (threatList) threatList.Add((player.SteamId, DateTime.UtcNow, j.EndObj().ToString()));
            Log($"threats: {player.Name} on {playfield}: {count} drone(s) ({nearest.faction.Label}), nearest {Math.Round(nearest.distance)} m");
        }

        /// <summary>The playfield's POIs of hostile factions with a prefab that has turrets, flagged when the player discovered them.</summary>
        static List<ArmedPoi> ReadArmedPois(string db, string save, TraderIndex idx, TurretRanges ranges, int playerId, string playfield, bool space,
            out Dictionary<int, Dictionary<int, int>> standings, out int factionKey)
        {
            int facGroup = -1, facId = -1;
            standings = null;
            ReadPlayerTradeData(db, playerId, playfield, out facGroup, out facId, out _, out _, out _, new List<KnownPoi>());
            try { var dat = Path.Combine(save, "game.dat"); if (File.Exists(dat)) standings = TraderIndex.ReadStandings(File.ReadAllBytes(dat), idx.IsNpcFaction); } catch { }

            factionKey = facGroup == 0 ? facId : -1;
            var result = new List<ArmedPoi>();
            using (var c = new SqliteConnection($"Data Source={db};Read Only=True;"))
            {
                c.Open();
                using (var q = c.CreateCommand())
                {
                    q.CommandText =
                        "SELECT e.entityid, e.name, s.bpname, e.facgroup, e.posx, e.posy, e.posz, " +
                        "EXISTS (SELECT 1 FROM DiscoveredPOIs d WHERE d.poiid = e.entityid AND (d.entityid = @p OR (d.facgroup = @fg AND d.facid = @fi))) " +
                        "FROM Entities e JOIN Structures s ON s.entityid = e.entityid JOIN Playfields pf ON pf.pfid = e.pfid " +
                        "WHERE pf.name = @pf AND e.ispoi = 1 AND e.isremoved = 0";
                    q.Parameters.AddWithValue("@p", playerId);
                    q.Parameters.AddWithValue("@fg", facGroup);
                    q.Parameters.AddWithValue("@fi", facId);
                    q.Parameters.AddWithValue("@pf", playfield);
                    using (var r = q.ExecuteReader())
                        while (r.Read())
                        {
                            var faction = idx.Faction(r[3] is DBNull ? -1 : Convert.ToInt32(r[3]));
                            if (!idx.IsHostile(standings, facGroup == 0 ? facId : -1, faction)) continue;
                            var prefab = r[2] as string;
                            if (ranges.Longest(idx.Facts(prefab)?.TurretBlocks, space) == null) continue;
                            result.Add(new ArmedPoi
                            {
                                Id = Convert.ToInt64(r[0]), Name = r[1] as string, Prefab = prefab, Faction = faction.Label,
                                X = Convert.ToDouble(r[4]), Y = Convert.ToDouble(r[5]), Z = Convert.ToDouble(r[6]),
                                Discovered = Convert.ToInt32(r[7]) > 0,
                            });
                        }
                }
            }
            return result;
        }

        /// <summary>/status: <c>threats.&lt;steamId&gt;</c> = the warnings of the last half minute.</summary>
        static void WriteThreats(Json j)
        {
            lock (threatList)
            {
                threatList.RemoveAll(x => DateTime.UtcNow - x.at > ThreatListed);
                j.Key("threats").Obj();
                foreach (var g in threatList.GroupBy(x => x.steamId))
                {
                    j.Key(g.Key).Arr();
                    foreach (var x in g) j.Raw(x.json);
                    j.EndArr();
                }
                j.EndObj();
            }
        }
    }
}
