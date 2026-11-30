using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Eleon.Modding;

namespace VoxtaBridge
{
    /// <summary>
    /// Boss blocks of POI end fights (RE2: <c>MechatankBoss</c>, <c>ProtoInfectorBoss</c>, <c>LegacyGravityBoss</c>), playfield
    /// server part. The game sends no event while a block takes damage. The dedi knows from the prefab headers (read at
    /// startup with the lore terminals) which POIs have boss blocks, and when a player enters one it asks the playfield
    /// server (<c>VBS:</c> packet: structure id TAB block names) to find them: the POI's block grid is scanned once (a few
    /// thousand blocks per tick, so the server doesn't stall). Then every snapshot reads each boss block's damage and hit
    /// points (<c>IBlock.GetDamage</c> / <c>GetHitPoints</c>) into the combat packet:
    /// <c>X TAB POI id TAB block name TAB damage TAB hit points TAB x,y,z</c>.
    /// </summary>
    public partial class BridgeMod
    {
        const int BossScanBlocksPerTick = 4000;
        // (no list of boss types here: the dedi names them per POI from the prefab header)

        sealed class BossScan
        {
            public int StructureId;
            public string Playfield;
            public int MinX, MinY, MinZ, MaxX, MaxY, MaxZ;
            public int X, Y, Z;
            public bool Done;
            public HashSet<int> Types;
            public readonly List<(int x, int y, int z, int type, string name)> Found = new List<(int, int, int, int, string)>();
        }

        static readonly Dictionary<int, BossScan> bossScans = new Dictionary<int, BossScan>();
        const string BossScanPrefix = "VBS:";
        static readonly Queue<(int structure, string[] names)> bossRequests = new Queue<(int, string[])>();

        /// <summary>Dedi packet (any thread): scan this structure for these boss block types.</summary>
        static void QueueBossScan(string body)
        {
            var parts = body.Split('\t');
            if (parts.Length < 2 || !int.TryParse(parts[0], out var id)) return;
            lock (bossRequests) bossRequests.Enqueue((id, parts[1].Split(',').Where(n => n.Length > 0).ToArray()));
        }

        /// <summary>PF main thread: start the requested scans (once per structure and process).</summary>
        static void StartRequestedBossScans(IEnumerable<IPlayfield> loaded)
        {
            while (true)
            {
                (int structure, string[] names) r;
                lock (bossRequests) { if (bossRequests.Count == 0) return; r = bossRequests.Dequeue(); }
                if (bossScans.ContainsKey(r.structure)) continue;
                ItemName(0);
                HashSet<int> types;
                lock (itemNames) types = new HashSet<int>(itemNames.Where(kv => r.names.Contains(kv.Value)).Select(kv => kv.Key));
                foreach (var pf in loaded)
                {
                    IStructure s = null;
                    try { if (pf.Entities.TryGetValue(r.structure, out var e)) s = e?.Structure; } catch { }
                    if (s == null) continue;
                    var scan = new BossScan
                    {
                        // the entity id (IStructure.Id is a different, structure-internal number)
                        StructureId = r.structure, Playfield = pf.Name, Types = types,
                        // block coordinates carry +128 on y (see Inside in TransferService)
                        MinX = s.MinPos.x, MinY = s.MinPos.y + 128, MinZ = s.MinPos.z, MaxX = s.MaxPos.x, MaxY = s.MaxPos.y + 128, MaxZ = s.MaxPos.z,
                    };
                    scan.X = scan.MinX; scan.Y = scan.MinY; scan.Z = scan.MinZ;
                    bossScans[r.structure] = scan;
                    Log($"boss scan: {s.Entity?.Name} ({r.structure}) for {string.Join(", ", r.names)}, " +
                        $"{(long)(scan.MaxX - scan.MinX + 1) * (scan.MaxY - scan.MinY + 1) * (scan.MaxZ - scan.MinZ + 1)} block positions");
                    break;
                }
            }
        }

        /// <summary>Every tick: a slice of the first unfinished scan.</summary>
        static void BossScanStep(IEnumerable<IPlayfield> loaded)
        {
            var scan = bossScans.Values.FirstOrDefault(sc => !sc.Done);
            if (scan == null) return;
            var pf = loaded.FirstOrDefault(p => p.Name == scan.Playfield);
            IStructure s = null;
            try { if (pf != null && pf.Entities.TryGetValue(scan.StructureId, out var e)) s = e?.Structure; } catch { }
            if (s == null) { bossScans.Remove(scan.StructureId); return; } // unloaded: the dedi asks again
            var types = scan.Types;
            for (var n = 0; n < BossScanBlocksPerTick && !scan.Done; n++)
            {
                try
                {
                    var b = s.GetBlock(scan.X, scan.Y, scan.Z);
                    if (b != null)
                    {
                        b.Get(out var type, out _, out _, out _);
                        if (types.Contains(type)) scan.Found.Add((scan.X, scan.Y, scan.Z, type, ItemName(type)));
                    }
                }
                catch { }
                if (++scan.X > scan.MaxX) { scan.X = scan.MinX; if (++scan.Z > scan.MaxZ) { scan.Z = scan.MinZ; if (++scan.Y > scan.MaxY) scan.Done = true; } }
            }
            if (scan.Done) Log($"boss scan: structure {scan.StructureId} done, {scan.Found.Count} boss block(s){(scan.Found.Count > 0 ? ": " + string.Join(", ", scan.Found.Select(f => f.name)) : "")}");
        }

        /// <summary>Snapshot: <c>X</c> lines for the boss blocks of the scanned POIs on this playfield (inside the combat lock).</summary>
        static void WriteBosses(StringBuilder sb, IPlayfield pf)
        {
            foreach (var scan in bossScans.Values.Where(sc => sc.Done && sc.Playfield == pf.Name && sc.Found.Count > 0))
            {
                IStructure s = null;
                try { if (pf.Entities.TryGetValue(scan.StructureId, out var e)) s = e?.Structure; } catch { }
                if (s == null) continue;
                foreach (var f in scan.Found.ToList())
                {
                    try
                    {
                        var b = s.GetBlock(f.x, f.y, f.z);
                        var type = -1;
                        b?.Get(out type, out _, out _, out _);
                        if (b == null || type != f.type) { scan.Found.Remove(f); continue; } // destroyed
                        sb.Append("X\t").Append(scan.StructureId).Append('\t').Append(f.name).Append('\t').Append(b.GetDamage()).Append('\t')
                          .Append(b.GetHitPoints()).Append('\t').Append(f.x).Append(',').Append(f.y).Append(',').Append(f.z).Append('\n');
                    }
                    catch { }
                }
            }
        }
    }
}
