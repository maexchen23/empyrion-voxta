using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Data.Sqlite;

namespace VoxtaBridge
{
    /// <summary>
    /// Places the pursued mission needs, on the player's playfield: POIs the player or their faction has discovered whose
    /// traders sell one of the mission's items (faction Neutral or better), and the mission's own POI. Part of the quest
    /// status in /status (<c>sightings.&lt;steamId&gt;</c>); the module announces the ones it hasn't seen.
    /// </summary>
    public partial class BridgeMod
    {
        static string ReadSightings(string db, DediPlayer player, QuestRow quest, IReadOnlyList<QuestRow> quests)
        {
            var idx = traderIndex;
            var mission = quest.Mission.Mission;
            if (idx == null || mission == null) return null;
            var wanted = mission.Needs.Where(n => !n.TokenId.HasValue).Select(n => n.Item).ToList();
            ReadPlayerTradeData(db, player.EntityId, player.Playfield, out var facGroup, out var facId, out _, out _, out _, new List<KnownPoi>());
            Dictionary<int, Dictionary<int, int>> standings = null;
            try { var dat = Path.Combine(SaveGameDir(), "game.dat"); if (File.Exists(dat)) standings = TraderIndex.ReadStandings(File.ReadAllBytes(dat), idx.IsNpcFaction); } catch { }
            var byPoi = quests.ToLookup(q => q.PoiId);

            var j = new Json().Obj().Prop("playfield", player.Playfield).Key("pois").Arr();
            using (var c = new SqliteConnection($"Data Source={db};Read Only=True;"))
            {
                c.Open();
                using (var q = c.CreateCommand())
                {
                    q.CommandText =
                        "SELECT e.entityid, e.name, s.bpname, e.facgroup FROM Entities e JOIN Structures s ON s.entityid = e.entityid " +
                        "JOIN Playfields pf ON pf.pfid = e.pfid WHERE pf.name = @pf AND e.isremoved = 0 AND " +
                        "EXISTS (SELECT 1 FROM DiscoveredPOIs d WHERE d.poiid = e.entityid AND (d.entityid = @p OR (d.facgroup = @fg AND d.facid = @fi)))";
                    q.Parameters.AddWithValue("@pf", player.Playfield);
                    q.Parameters.AddWithValue("@p", player.EntityId);
                    q.Parameters.AddWithValue("@fg", facGroup);
                    q.Parameters.AddWithValue("@fi", facId);
                    using (var r = q.ExecuteReader())
                        while (r.Read())
                        {
                            var id = Convert.ToInt64(r[0]);
                            var prefab = r[2] as string;
                            var handIn = id == quest.PoiId;
                            var sells = handIn ? new List<string>() : idx.SoldAt(prefab, wanted);
                            if (!handIn && sells.Count == 0) continue;
                            var faction = idx.Faction(r[3] is DBNull ? -1 : Convert.ToInt32(r[3]));
                            if (!handIn && !TraderIndex.NeutralOrBetter(idx.Standing(standings, facGroup == 0 ? facId : -1, faction))) continue;
                            // one key per mission and POI: a follow-up mission is a new one
                            j.Obj().Prop("key", $"{quest.State}#{mission.Number}|{id}").Prop("poi", r[1] as string);
                            if (faction != null) j.Prop("faction", faction.Label);
                            if (handIn) j.Prop("handIn", true);
                            j.Key("sells").Arr();
                            foreach (var item in sells) j.Val(item);
                            j.EndArr();
                            if (!handIn && TradeLock(prefab, id, byPoi) is string locked) j.Prop("locked", locked);
                            j.EndObj();
                        }
                }
            }
            return j.EndArr().EndObj().ToString();
        }
    }
}
