using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Eleon.Modding;
using UnityEngine;

namespace VoxtaBridge
{
    /// <summary>
    /// Single player: the game client simulates the playfield itself, so the mod plays both roles in one process.
    ///
    /// - The mod is loaded by the client (ModTargets: Client). IApplication.Mode is evaluated on every read: in the main
    ///   menu and in a multiplayer client it is Client, while a single-player game runs it is SinglePlayer. The role is
    ///   therefore chosen on GameEntered(true), and an MP client never starts anything.
    /// - The dedi part (HTTP, player list, global.db, trader index) and the playfield part (structures, containers,
    ///   snapshot) run side by side; INetwork's dedi/playfield packets don't exist in the client (both sends return
    ///   false), so <see cref="SendToDedi"/> and <see cref="SendToPf"/> hand the packets over in-process.
    /// - API1 is not available. <see cref="SpApi1"/> answers the few requests the bridge relies on (player inventory
    ///   read/write, player info, teleport of the local player, add item) from ModApi v2 and the game objects.
    /// </summary>
    public partial class BridgeMod
    {
        static volatile bool spActive;
        static bool clientHooked;
        static int mainThreadId = -1;
        static DateTime nextSpInfo = DateTime.MinValue;
        static volatile bool spInfoNow;

        /// <summary>True while this process is a single-player game with the bridge running.</summary>
        static bool SinglePlayerActive => spActive;

        /// <summary>This process runs the dedi part (HTTP, player list, global.db).</summary>
        static bool DediRole => mode == ApplicationMode.DedicatedServer || spActive;

        /// <summary>This process runs the playfield part (structures, containers).</summary>
        static bool PfRole => mode == ApplicationMode.PlayfieldServer || spActive;

        /// <summary>API1 or its single-player stand-in can answer player inventory requests.</summary>
        static bool Api1Available => legacy != null || spActive;

        // ----- lifecycle ---------------------------------------------------------------------------

        /// <summary>Client process: wait for a game; start the single-player role only if it is one.</summary>
        static void InitClient()
        {
            if (clientHooked) return;
            clientHooked = true;
            api.Application.GameEntered += entered =>
            {
                try
                {
                    var now = api.Application.Mode;
                    recheckUntil = DateTime.MinValue;
                    if (entered && now == ApplicationMode.SinglePlayer) StartSinglePlayer();
                    else if (entered)
                    {
                        // in case the game marks the single-player session a moment after GameEntered: look again for 30 s
                        recheckUntil = DateTime.UtcNow.AddSeconds(30);
                        Log($"game entered as {now}: multiplayer client, the bridge stays off here (re-checked for 30 s)");
                    }
                    else if (spActive) StopSinglePlayer();
                }
                catch (Exception e) { api.LogError($"[{ModName}] single player {(entered ? "start" : "stop")} failed: {e}"); }
            };
            // Playfields are collected all the time (cheap): the SP game loads its first playfield before GameEntered.
            api.Application.OnPlayfieldLoaded += pf =>
            {
                lock (playfields) if (!playfields.Contains(pf)) playfields.Add(pf);
                if (spActive) Log($"playfield loaded: {pf.Name} ({pf.PlayfieldType}, system {pf.SolarSystemName})");
            };
            api.Application.OnPlayfieldUnloading += pf =>
            {
                lock (playfields) playfields.Remove(pf);
                if (spActive) Log($"playfield unloading: {pf.Name}");
            };
            api.Application.Update += OnUpdate;
            Log("client: waiting for a game (the bridge starts in single player only)");
            // loaded into a game that already runs (GameEntered has passed): start now
            if (api.Application.Mode == ApplicationMode.SinglePlayer && api.Application.State == GameState.Running) StartSinglePlayer();
        }

        static void StartSinglePlayer()
        {
            if (spActive) return;
            mode = ApplicationMode.SinglePlayer;
            var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            config = BridgeConfig.LoadOrCreate(dir, Log);
            ResetSaveGameState();
            ResetSpPda();
            spActive = true; // before the game text load: its worker checks the role
            StartGameTextLoad();
            if (!spHooksDone)
            {
                spHooksDone = true;
                ChatHook();
                ProbeHook();
                FightHook();
                CombatHook();
            }
            Log($"single player: bridge started, save {SaveGameDir() ?? "?"}, scenario {scenarioDir ?? "vanilla"}");
            try
            {
                http = new HttpServer(config.BindAddress, config.Port, Handle, Log);
                http.Start();
            }
            catch (Exception e)
            {
                http = null;
                api.LogError($"[{ModName}] listener failed on {config.BindAddress}:{config.Port}: {e}");
            }
        }

        static bool spHooksDone;

        static void StopSinglePlayer()
        {
            spActive = false;
            try { http?.Stop(); } catch { }
            http = null;
            lock (sync)
            {
                dediPlayers = new Dictionary<int, DediPlayer>();
                playersJson = "[]";
                legacyPlayerInfo.Clear();
                pfSnapshots.Clear();
            }
            mode = ApplicationMode.Client;
            Log("single player: game left, bridge stopped");
        }

        /// <summary>Another save can be loaded in the same client session: forget everything tied to the old one.</summary>
        static void ResetSaveGameState()
        {
            saveGameDir = null;
            lock (itemNames) { itemNames.Clear(); ownMappingLoaded = false; }
        }

        // ----- one tick in single player ------------------------------------------------------------

        static DateTime recheckUntil = DateTime.MinValue, nextRecheck = DateTime.MinValue;

        static void SinglePlayerTick(DateTime now)
        {
            RunMainQueue();
            if (!spActive && now < recheckUntil && now >= nextRecheck)
            {
                nextRecheck = now.AddSeconds(1);
                if (api.Application.Mode == ApplicationMode.SinglePlayer)
                {
                    recheckUntil = DateTime.MinValue;
                    Log("single player recognised after GameEntered");
                    StartSinglePlayer();
                }
            }
            if (!spActive) return;
            if (now >= nextSpInfo || spInfoNow)
            {
                // every second, like the dedi's API1 Player_Info refresh
                nextSpInfo = now.AddSeconds(1);
                spInfoNow = false;
                try { SpPlayerInfo(); } catch (Exception e) { Log($"sp player info failed: {e.Message}"); }
            }
            try { SpPdaTick(now); } catch (Exception e) { Log($"sp pda failed: {e.Message}"); }
            DediTick(now);
            PfTick(now);
        }

        // ----- in-process packets -------------------------------------------------------------------

        /// <summary>Playfield part → dedi part: network packet, or a direct call in single player.</summary>
        static bool SendToDedi(byte[] data, string playfieldName)
        {
            if (spActive) { OnPlayfieldPacket("local", playfieldName, data); return true; }
            return api.Network.SendToDedicatedServer(ModName, data, playfieldName);
        }

        /// <summary>Dedi part → playfield part: network packet, or a direct call in single player.</summary>
        static bool SendToPf(string playfieldName, byte[] data)
        {
            if (spActive) { OnDediPacket("local", playfieldName, data); return true; }
            return api.Network.SendToPlayfieldServer(ModName, playfieldName, data);
        }

        // ----- running code on the game thread from HTTP threads -----------------------------------

        sealed class MainCall
        {
            public Action Work;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            // both under the mainQueue lock: a timed-out call must not run late (a late write could duplicate items),
            // and one that already started is waited for instead of being reported as failed
            public bool Cancelled, Started;
        }

        static readonly Queue<MainCall> mainQueue = new Queue<MainCall>();

        /// <summary>Runs <paramref name="f"/> on the game thread and waits for it; null result after the timeout.</summary>
        static T OnMain<T>(Func<T> f, int timeoutMs = 5000) where T : class
        {
            if (Thread.CurrentThread.ManagedThreadId == mainThreadId) return f();
            T result = null;
            Exception error = null;
            var call = new MainCall();
            call.Work = () =>
            {
                try { result = f(); }
                catch (Exception e) { error = e; }
            };
            lock (mainQueue) mainQueue.Enqueue(call);
            if (!call.Done.Wait(timeoutMs))
            {
                bool started;
                lock (mainQueue)
                {
                    started = call.Started;
                    if (!started) { call.Cancelled = true; return null; }
                }
                call.Done.Wait(); // running on the game thread right now: its outcome must be reported
            }
            if (error != null) throw new Exception(error.Message, error);
            return result;
        }

        static void RunMainQueue()
        {
            mainThreadId = Thread.CurrentThread.ManagedThreadId;
            while (true)
            {
                MainCall call;
                lock (mainQueue)
                {
                    if (mainQueue.Count == 0) return;
                    call = mainQueue.Dequeue();
                    if (call.Cancelled) continue;
                    call.Started = true;
                }
                try { call.Work(); }
                finally { call.Done.Set(); }
            }
        }

        // ----- API1 stand-in ------------------------------------------------------------------------

        sealed class SpError
        {
            public readonly string Message;
            public SpError(string m) { Message = m; }
            public override string ToString() => Message;
        }

        /// <summary>Single player: the API1 requests the bridge needs, answered in-process (HTTP thread; waits for the game thread).</summary>
        static (bool ok, CmdId evt, object data) SpApi1(CmdId cmd, object payload)
        {
            (bool, CmdId, object) Fail(string why) => (false, CmdId.Event_Error, new SpError(why));
            try
            {
                switch (cmd)
                {
                    case CmdId.Request_Player_GetInventory when payload is Id id:
                    {
                        var inv = OnMain(() => ReadLocalInventory(id.id));
                        return inv == null ? Fail("no answer from the game thread") : (true, CmdId.Event_Player_Inventory, (object)inv);
                    }
                    case CmdId.Request_Player_SetInventory when payload is Inventory inv:
                    {
                        var err = OnMain(() => WriteLocalInventory(inv.playerId, inv.toolbelt, inv.bag) ?? "");
                        if (err == null) return Fail("no answer from the game thread");
                        if (err.Length > 0) return Fail(err);
                        spInfoNow = true;
                        return (true, CmdId.Event_Player_Inventory, (object)inv);
                    }
                    case CmdId.Request_Player_AddItem when payload is IdItemStack add:
                    {
                        var err = OnMain(() => AddToLocalInventory(add.id, add.itemStack) ?? "");
                        if (err == null) return Fail("no answer from the game thread");
                        if (err.Length > 0) return Fail(err);
                        spInfoNow = true;
                        return (true, CmdId.Event_Ok, null);
                    }
                    case CmdId.Request_Player_Info:
                        spInfoNow = true;
                        return (true, CmdId.Event_Ok, null);
                    case CmdId.Request_Entity_Teleport when payload is IdPositionRotation tp:
                    {
                        // RE2's own micro jump drive does the same on the client: LocalPlayer.Teleport(pos); a pilot's ship follows.
                        var err = OnMain(() =>
                        {
                            var p = LocalPlayerFor(tp.id);
                            if (p == null) return "only the local player can be teleported in single player";
                            return p.Teleport(new Vector3(tp.pos.x, tp.pos.y, tp.pos.z)) ? "" : "the game refused the teleport";
                        });
                        if (err == null) return Fail("no answer from the game thread");
                        return err.Length > 0 ? Fail(err) : (true, CmdId.Event_Ok, null);
                    }
                    default:
                        return Fail($"{cmd} is not available in single player");
                }
            }
            catch (Exception e) { return Fail(e.Message); }
        }

        /// <summary>The local player, if it has this entity id (game thread).</summary>
        static IPlayer LocalPlayerFor(int entityId)
        {
            var p = api.Application.LocalPlayer;
            return p != null && p.Id == entityId ? p : null;
        }

        /// <summary>Game thread: the API1-shaped inventory of the local player.</summary>
        static Inventory ReadLocalInventory(int playerId)
        {
            var p = LocalPlayerFor(playerId);
            if (p == null) return null;
            return new Inventory(playerId, (p.Toolbar ?? new List<ItemStack>()).ToArray(), (p.Bag ?? new List<ItemStack>()).ToArray());
        }

        /// <summary>Game thread: append one stack to the bag (debug give); null = done, else why not.</summary>
        static string AddToLocalInventory(int playerId, ItemStack stack)
        {
            var inv = ReadLocalInventory(playerId);
            if (inv == null) return "only the local player's inventory can be changed in single player";
            var bag = inv.bag.ToList();
            bag.Add(stack);
            return WriteLocalInventory(playerId, inv.toolbelt, bag.ToArray());
        }

        // ----- player info, the way the dedi gets it from API1 --------------------------------------

        static MethodInfo gamePlayerInfo;
        static bool gamePlayerInfoLooked;

        /// <summary>
        /// The local player's game object has the method the client uses to report itself to a server: PlayerInfo (),
        /// the same data API1's Player_Info gives the dedi. Found by shape (the only
        /// parameterless method returning PlayerInfo); null when absent or ambiguous (then <see cref="SpPlayerInfo"/>
        /// builds it from ModApi v2).
        /// </summary>
        static PlayerInfo GamePlayerInfo(IPlayer p)
        {
            var obj = p.GetType().GetProperty("Entity", BindingFlags.Public | BindingFlags.Instance)?.GetValue(p, null);
            if (obj == null) return null;
            if (!gamePlayerInfoLooked)
            {
                gamePlayerInfoLooked = true;
                var hits = obj.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .Where(m => m.ReturnType == typeof(PlayerInfo) && m.GetParameters().Length == 0)
                    .GroupBy(m => m.GetBaseDefinition()).Select(g => g.First()).ToList();
                gamePlayerInfo = hits.Count == 1 ? hits[0] : null;
                Log(gamePlayerInfo != null
                    ? $"sp player info: game method {obj.GetType().Name}.{gamePlayerInfo.Name}()"
                    : $"sp player info: {hits.Count} game methods found, using ModApi v2");
            }
            if (gamePlayerInfo == null || !gamePlayerInfo.DeclaringType.IsInstanceOfType(obj)) return null;
            return gamePlayerInfo.Invoke(obj, null) as PlayerInfo;
        }

        /// <summary>Game thread, every second: the local player's PlayerInfo into the API1 handler (the game's own, or built from ModApi v2).</summary>
        static void SpPlayerInfo()
        {
            var p = api.Application.LocalPlayer;
            if (p == null) return;
            PlayerInfo game = null;
            try { game = GamePlayerInfo(p); }
            catch (Exception e) { Log($"sp player info: game method failed, using ModApi v2: {e.Message}"); gamePlayerInfo = null; }
            if (game != null)
            {
                // the client leaves the ids to the server
                game.entityId = p.Id;
                if (string.IsNullOrEmpty(game.steamId)) game.steamId = p.SteamId;
                if (string.IsNullOrEmpty(game.playerName)) game.playerName = p.Name;
                game.playfield = PlayfieldOf(p) ?? game.playfield ?? "";
                OnPlayerInfo(game);
                return;
            }
            var pos = p.Position;
            var rot = p.Rotation.eulerAngles;
            var pi = new PlayerInfo
            {
                entityId = p.Id, playerName = p.Name, steamId = p.SteamId, steamOwnerId = p.SteamOwnerId,
                playfield = PlayfieldOf(p) ?? "", startPlayfield = p.StartPlayfield,
                pos = new PVector3(pos.x, pos.y, pos.z), rot = new PVector3(rot.x, rot.y, rot.z),
                origin = p.Origin, factionGroup = (byte)p.FactionData.Group, factionId = p.FactionData.Id, factionRole = (byte)p.FactionRole,
                health = p.Health, healthMax = p.HealthMax, oxygen = p.Oxygen, oxygenMax = p.OxygenMax,
                stamina = p.Stamina, staminaMax = p.StaminaMax, food = p.Food, foodMax = p.FoodMax,
                radiation = p.Radiation, radiationMax = p.RadiationMax, bodyTemp = p.BodyTemp, bodyTempMax = p.BodyTempMax,
                kills = p.Kills, died = p.Died, credits = p.Credits, exp = p.ExperiencePoints, upgrade = p.UpgradePoints,
                toolbar = (p.Toolbar ?? new List<ItemStack>()).ToArray(), bag = (p.Bag ?? new List<ItemStack>()).ToArray(),
                permission = p.Permission,
            };
            OnPlayerInfo(pi);
        }

        /// <summary>Name of the loaded playfield the player is on (game thread).</summary>
        static string PlayfieldOf(IPlayer p)
        {
            List<IPlayfield> loaded;
            lock (playfields) loaded = playfields.ToList();
            foreach (var pf in loaded)
            {
                try { if (pf.Players != null && pf.Players.ContainsKey(p.Id)) return pf.Name; } catch { }
            }
            return null;
        }

        /// <summary>
        /// Single player: the player list from GetPlayerDataFor can lag behind a playfield change; the loaded playfield
        /// that has the player is the one requests must go to (game thread).
        /// </summary>
        static void FixLocalPlayfield(Dictionary<int, DediPlayer> players)
        {
            var p = api.Application.LocalPlayer;
            if (p == null) return;
            if (!players.TryGetValue(p.Id, out var dp)) return;
            var pf = PlayfieldOf(p);
            if (pf != null) dp.Playfield = pf;
            dp.Online = true;
        }

        // ----- scenario of a single-player save ------------------------------------------------------

        /// <summary>
        /// GetPathFor(ActiveScenario) is empty in the client too. The save's game.dat names the scenario: a folder under
        /// Content/Scenarios, or a Steam Workshop id (<see cref="SaveGameFiles.ScenarioCandidates"/>).
        /// </summary>
        static string ScenarioFromSaveGame(string contentDir)
        {
            try
            {
                var save = SaveGameDir();
                if (save == null) { Log("scenario: no save folder"); return null; }
                var dat = Path.Combine(save, "game.dat");
                if (!File.Exists(dat)) { Log($"scenario: {dat} not found"); return null; }
                var candidates = SaveGameFiles.ScenarioCandidates(File.ReadAllBytes(dat), contentDir);
                var found = candidates.FirstOrDefault(Directory.Exists);
                if (found == null) Log($"scenario: none of [{string.Join(", ", candidates)}] exists (vanilla?)");
                return found;
            }
            catch (Exception e)
            {
                Log($"scenario: could not read it from the save: {e.Message}");
                return null;
            }
        }
    }
}
