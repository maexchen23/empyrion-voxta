using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Mono.Data.Sqlite;

namespace VoxtaBridge
{
    /// <summary>One player's record at one POI (per POI generation: a regenerated POI starts a new one).</summary>
    public sealed class PoiRecord
    {
        public long PoiId;
        public int Player;
        public int Generation;
        public string Name, Playfield, Prefab;
        /// <summary>Owner when first seen with a core ("group/id"), and whether the core is gone since (see <see cref="PoiOwner"/>).</summary>
        public string Owner;
        public bool LostCore;
        /// <summary>Kills by NPC class.</summary>
        public Dictionary<string, int> Kills = new Dictionary<string, int>(StringComparer.Ordinal);
        public double TimeS;
        public int Deaths;
        public long Shots;
        /// <summary>The player saw the core go down (the clock stopped, the summary was given).</summary>
        public bool CoreDown;
        /// <summary>The POI's story was told (first entry).</summary>
        public bool Introduced;
        public DateTime FirstUtc, LastUtc;

        public int KillCount => Kills.Values.Sum();

        public static string EncodeKills(Dictionary<string, int> kills) =>
            string.Join(";", kills.Where(kv => kv.Value > 0).OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => kv.Key + "=" + kv.Value.ToString(CultureInfo.InvariantCulture)));

        public static Dictionary<string, int> DecodeKills(string s)
        {
            var d = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var part in (s ?? "").Split(';'))
            {
                var eq = part.LastIndexOf('=');
                if (eq <= 0 || !int.TryParse(part.Substring(eq + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) continue;
                d[part.Substring(0, eq)] = n;
            }
            return d;
        }

        /// <summary>The same POI as a fresh one (regenerated): stats cleared, the owner kept.</summary>
        public PoiRecord NextGeneration(DateTime now) => new PoiRecord
        {
            PoiId = PoiId, Player = Player, Generation = Generation + 1, Name = Name, Playfield = Playfield, Prefab = Prefab,
            Owner = Owner, FirstUtc = now, LastUtc = now,
        };
    }

    /// <summary>
    /// SQLite persistence for <see cref="PoiRecord"/>: table <c>PoiStats</c> in <c>VoxtaBridge.db</c> next to the bridge
    /// config (the same file as the structure sizes). Only the dedi writes it.
    /// </summary>
    public static class PoiStatsStore
    {
        static bool initialised;

        static SqliteConnection Open(string path)
        {
            var c = new SqliteConnection($"Data Source={path};Version=3;");
            c.Open();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "PRAGMA busy_timeout = 3000;";
                cmd.ExecuteNonQuery();
                if (!initialised)
                {
                    cmd.CommandText =
                        "PRAGMA journal_mode = WAL;" +
                        "CREATE TABLE IF NOT EXISTS PoiStats (" +
                        " poiid INTEGER NOT NULL, player INTEGER NOT NULL, gen INTEGER NOT NULL, name TEXT, playfield TEXT, prefab TEXT," +
                        " owner TEXT, lostcore INTEGER NOT NULL, kills TEXT, times REAL NOT NULL, deaths INTEGER NOT NULL," +
                        " shots INTEGER NOT NULL, coredown INTEGER NOT NULL, introduced INTEGER NOT NULL, firstutc TEXT, lastutc TEXT," +
                        " PRIMARY KEY (poiid, player));";
                    cmd.ExecuteNonQuery();
                    initialised = true;
                }
            }
            return c;
        }

        static string Utc(DateTime t) => t.ToString("o", CultureInfo.InvariantCulture);
        static DateTime ParseUtc(object o) =>
            o is string s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : DateTime.MinValue;

        public static PoiRecord Read(string path, long poiId, int player)
        {
            using (var c = Open(path))
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT gen, name, playfield, prefab, owner, lostcore, kills, times, deaths, shots, coredown, introduced, firstutc, lastutc " +
                                  "FROM PoiStats WHERE poiid = @poi AND player = @p";
                cmd.Parameters.AddWithValue("@poi", poiId);
                cmd.Parameters.AddWithValue("@p", player);
                using (var r = cmd.ExecuteReader())
                {
                    if (!r.Read()) return null;
                    return new PoiRecord
                    {
                        PoiId = poiId, Player = player, Generation = Convert.ToInt32(r[0]),
                        Name = r[1] as string, Playfield = r[2] as string, Prefab = r[3] as string, Owner = r[4] as string,
                        LostCore = Convert.ToInt32(r[5]) != 0, Kills = PoiRecord.DecodeKills(r[6] as string),
                        TimeS = Convert.ToDouble(r[7]), Deaths = Convert.ToInt32(r[8]), Shots = Convert.ToInt64(r[9]),
                        CoreDown = Convert.ToInt32(r[10]) != 0, Introduced = Convert.ToInt32(r[11]) != 0,
                        FirstUtc = ParseUtc(r[12]), LastUtc = ParseUtc(r[13]),
                    };
                }
            }
        }

        public static void Write(string path, PoiRecord rec)
        {
            using (var c = Open(path))
            using (var cmd = c.CreateCommand())
            {
                // INSERT OR REPLACE, not ON CONFLICT … DO UPDATE: the game's bundled sqlite3.dll may predate 3.24
                cmd.CommandText =
                    "INSERT OR REPLACE INTO PoiStats (poiid, player, gen, name, playfield, prefab, owner, lostcore, kills, times, deaths, shots, coredown, introduced, firstutc, lastutc) " +
                    "VALUES (@poi, @p, @gen, @name, @pf, @prefab, @owner, @lost, @kills, @time, @deaths, @shots, @core, @intro, @first, @last)";
                cmd.Parameters.AddWithValue("@poi", rec.PoiId);
                cmd.Parameters.AddWithValue("@p", rec.Player);
                cmd.Parameters.AddWithValue("@gen", rec.Generation);
                cmd.Parameters.AddWithValue("@name", rec.Name ?? "");
                cmd.Parameters.AddWithValue("@pf", rec.Playfield ?? "");
                cmd.Parameters.AddWithValue("@prefab", (object)rec.Prefab ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@owner", (object)rec.Owner ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@lost", rec.LostCore ? 1 : 0);
                cmd.Parameters.AddWithValue("@kills", PoiRecord.EncodeKills(rec.Kills));
                cmd.Parameters.AddWithValue("@time", rec.TimeS);
                cmd.Parameters.AddWithValue("@deaths", rec.Deaths);
                cmd.Parameters.AddWithValue("@shots", rec.Shots);
                cmd.Parameters.AddWithValue("@core", rec.CoreDown ? 1 : 0);
                cmd.Parameters.AddWithValue("@intro", rec.Introduced ? 1 : 0);
                cmd.Parameters.AddWithValue("@first", Utc(rec.FirstUtc));
                cmd.Parameters.AddWithValue("@last", Utc(rec.LastUtc));
                cmd.ExecuteNonQuery();
            }
        }
    }
}
