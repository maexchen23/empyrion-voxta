using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Eleon.Modding;
using Eleon.Pda; // ChapterData (ModApi); ChapterState is in the game assembly, reached by name

namespace VoxtaBridge
{
    /// <summary>
    /// Single player: PDA chapter events. A server reports chapter changes through API1 (Event_PdaStateChange →
    /// <see cref="RecordPda"/>: fights, repeatable-mission cooldowns, quest log). The client has no API1 and its own PDA
    /// event is only sent to a remote server, so the bridge polls the local PDA once a second, turns changes into the
    /// same <see cref="PdaStateInfo"/> (<see cref="PdaTracker"/>) and hands them to the same <see cref="RecordPda"/>.
    ///
    /// Found without obfuscated names (game thread only):
    /// - PDA root: the static getter <c>IPda.Activate</c> calls first (PdaBridge's IL);
    /// - read from the local player's game object: its one field of the manager type, where the manager type is that of
    ///   the root's one field whose type has exactly one <c>Eleon.Pda.ChapterState</c> field (the active
    ///   chapter) and exactly one <c>List&lt;ChapterState&gt;</c> field (every chapter's state, ExecCount = completions);
    /// - chapter data by id: what <c>new ChapterState(int)</c> calls (a static getter, then <c>ChapterData (int)</c>), for the
    ///   chapter title the events carry (the same name the server sends).
    /// Any surprise switches the poller off with one log line; nothing else depends on it.
    /// </summary>
    public partial class BridgeMod
    {
        static GamePda.Access pdaAccess;
        static string pdaAccessError;
        static PdaTracker pdaTracker;
        static bool pdaWaitLogged, pdaReadLogged;
        static DateTime nextPdaPoll = DateTime.MinValue;
        static readonly Dictionary<int, string> pdaTitles = new Dictionary<int, string>();

        /// <summary>A new game: start a new baseline (the first poll reports only a running chapter).</summary>
        static void ResetSpPda()
        {
            pdaTracker = new PdaTracker();
            pdaAccessError = null;
            pdaWaitLogged = pdaReadLogged = false;
            lock (pdaTitles) pdaTitles.Clear();
        }

        /// <summary>Game thread, every tick in single player (polls once a second).</summary>
        static void SpPdaTick(DateTime now)
        {
            if (now < nextPdaPoll || pdaAccessError != null) return;
            nextPdaPoll = now.AddSeconds(1);
            var player = api.Application.LocalPlayer;
            if (player == null) return;
            try
            {
                var acc = pdaAccess ?? (pdaAccess = ResolvePda());
                var manager = PlayerPdaManager(acc, player);
                if (manager == null) // the game creates it on the player some time after the load
                {
                    if (!pdaWaitLogged) Log("sp pda: the player has no chapter state yet, waiting");
                    pdaWaitLogged = true;
                    return;
                }
                int Id(object st) => st == null || (bool)acc.StateDummy.GetValue(st) ? 0 : (int)acc.StateId.GetValue(st);
                var activeId = Id(acc.ActiveField.GetValue(manager));
                var counts = new Dictionary<int, int>();
                if (acc.StatesField.GetValue(manager) is IEnumerable states)
                    foreach (var st in states)
                        if (Id(st) is int sid && sid != 0) counts[sid] = Convert.ToInt32(acc.StateExecCount.GetValue(st));

                if (!pdaReadLogged)
                {
                    pdaReadLogged = true;
                    Log($"sp pda: reading {counts.Count} chapter states, active chapter {(activeId == 0 ? "none" : PdaTitle(acc, activeId) ?? activeId.ToString())}");
                }

                if (pdaTracker == null) pdaTracker = new PdaTracker();
                foreach (var (chapter, change) in pdaTracker.Update(activeId, counts))
                {
                    var title = PdaTitle(acc, chapter);
                    if (title == null) { Log($"sp pda: chapter {chapter} {change}, title unknown, skipped"); continue; }
                    var psi = new PdaStateInfo
                    {
                        Name = title,
                        PlayerId = player.Id,
                        StateChange = change == PdaTracker.Change.Activated ? PdaStateChange.ChapterActivated
                            : change == PdaTracker.Change.Completed ? PdaStateChange.ChapterCompleted : PdaStateChange.ChapterDeactivated,
                    };
                    RecordPda(psi); // the same handler API1's Event_PdaStateChange goes to on a server
                }
            }
            catch (Exception e)
            {
                pdaAccessError = e.Message;
                Log("sp pda: switched off: " + e.Message);
            }
        }

        /// <summary>The chapter state on the local player's game object (reached the same way as the inventory).</summary>
        static object PlayerPdaManager(GamePda.Access acc, IPlayer player)
        {
            if (invAccess == null) invAccess = GameInventory.Resolve(player.GetType(), typeof(ItemStack));
            var owner = invAccess.PlayerField.GetValue(player);
            if (owner == null) return null;
            var fields = GamePda.ManagerFields(owner.GetType(), acc);
            if (fields.Count != 1) throw new Exception($"{owner.GetType().Name}: {fields.Count} PDA manager fields");
            return fields[0].GetValue(owner);
        }

        static string PdaTitle(GamePda.Access acc, int chapter)
        {
            lock (pdaTitles)
                if (pdaTitles.TryGetValue(chapter, out var known)) return known;
            var db = acc.DbGetter.Invoke(null, null);
            var title = (acc.DbLookup.Invoke(db, new object[] { chapter }) as ChapterData)?.ChapterTitle;
            if (title != null) lock (pdaTitles) pdaTitles[chapter] = title;
            return title;
        }

        static GamePda.Access ResolvePda()
        {
            // by type name, not through api.PDA: in single player that stayed null long after the PDA was loaded
            var game = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(x => x.GetName().Name == "Assembly-CSharp");
            var bridge = game?.GetType("Eleon.ModBridge.PdaBridge") ?? throw new Exception("Eleon.ModBridge.PdaBridge not found");
            var stateType = game.GetType("Eleon.Pda.ChapterState") ?? throw new Exception("Eleon.Pda.ChapterState not found");
            var acc = GamePda.Resolve(bridge, stateType, typeof(ChapterData));
            Log("sp pda: " + acc.Describe());
            return acc;
        }
    }
}
