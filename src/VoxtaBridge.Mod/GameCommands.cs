using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace VoxtaBridge
{
    public static partial class GameInternals
    {
        /// <summary>
        /// Playfield server: run a console command as if the player's client had sent it, without the game's permission check
        /// (the caller decides what may run: see <see cref="StatusEffectCommand"/>). Returns the command's output lines, or
        /// null with the error. Main thread only.
        ///
        /// Shapes (game build of 2026-11): a client connection type C (has a field of type <c>CSteamID</c>); the console
        /// runner R has exactly one method bool (string, C, out List&lt;string&gt;) (the command, the client, its output) and a
        /// static field of type R; the network manager N has a static field of type N and exactly one method List&lt;C&gt; ()
        /// (the connected clients). The runner is what the game calls after its permission check for a client's command.
        /// </summary>
        public static List<string> RunAsPlayer(string steamId, int entityId, string command, bool allowUnverified, out string error)
        {
            error = Gate(allowUnverified);
            if (error != null) return null;
            if (!CommandShapes(out var sh, out error)) return null;
            var runner = sh.RunnerInstance.GetValue(null);
            if (runner == null) { error = "the game's console is not running"; return null; }
            var client = FindClient(sh, steamId, entityId, out error);
            if (client == null) return null;

            var args = new object[] { command, client, null };
            var ok = (bool)sh.Run.Invoke(runner, args);
            // the output list is the runner's own buffer, cleared on the next command: copy it
            var output = (args[2] as IEnumerable)?.Cast<object>().Select(o => o?.ToString() ?? "").ToList() ?? new List<string>();
            if (!ok) { error = "the game did not run the command" + (output.Count > 0 ? ": " + string.Join(" ", output) : ""); return null; }
            return output;
        }

        /// <summary>
        /// Playfield server: hand a console command to the player's client to run there, as the server does after its
        /// permission check for commands that act on the client's own player (status effects live on the client): the
        /// "console reply" packet with the run flag set. Fire and forget: the output only shows in the player's console.
        /// Null = sent, else the error.
        ///
        /// Shapes: the client connection C has exactly one method void (B, int) (send a packet, B = the abstract packet type);
        /// the console reply is the one subclass of B with a constructor (string, bool) whose package id reads "ConsoleCmdClient".
        /// </summary>
        public static string SendToClient(string steamId, int entityId, string command, bool allowUnverified)
        {
            var error = Gate(allowUnverified);
            if (error != null) return error;
            if (!CommandShapes(out var sh, out error)) return error;
            if (sh.Send == null || sh.Reply == null) return sh.ReplyError ?? "the game's console reply packet was not found (game update?)";
            var client = FindClient(sh, steamId, entityId, out error);
            if (client == null) return error;
            sh.Send.Invoke(client, new[] { sh.Reply.Invoke(new object[] { command, true }), (object)(-1) });
            return null;
        }

        static object FindClient(CommandShape sh, string steamId, int entityId, out string error)
        {
            error = null;
            var manager = sh.ClientsInstance.GetValue(null);
            if (manager == null) { error = "the game's network manager is not running"; return null; }
            if (!(sh.Clients.Invoke(manager, null) is IEnumerable clients)) { error = "the game's client list is not available"; return null; }

            // the client connection: by SteamID (a ulong or CSteamID field), else by the entity id (an int field)
            object client = null, byEntity = null;
            var seen = new List<string>();
            foreach (var c in clients)
            {
                if (c == null) continue;
                var ids = AllFields(c.GetType())
                    .Where(f => f.FieldType == typeof(ulong) || f.FieldType == typeof(int) || f.FieldType.Name == "CSteamID")
                    .Select(f => (f.FieldType, value: f.GetValue(c)?.ToString())).ToList();
                seen.Add(string.Join("/", ids.Select(x => x.value)));
                if (ids.Any(x => x.FieldType != typeof(int) && x.value == steamId)) { client = c; break; }
                if (entityId > 0 && ids.Any(x => x.FieldType == typeof(int) && x.value == entityId.ToString(System.Globalization.CultureInfo.InvariantCulture))) byEntity = byEntity ?? c;
            }
            client = client ?? byEntity;
            if (client == null)
                error = $"the player's client connection was not found on this playfield server ({seen.Count} client(s): {string.Join("; ", seen)})";
            return client;
        }

        sealed class CommandShape
        {
            public MethodInfo Run, Clients, Send;
            public FieldInfo RunnerInstance, ClientsInstance;
            public ConstructorInfo Reply;
            public string ReplyError;
        }

        static CommandShape commandShape;
        static string commandShapeError;

        static bool CommandShapes(out CommandShape sh, out string error)
        {
            if (commandShape == null && commandShapeError == null)
            {
                try { commandShape = FindCommandShapes(out commandShapeError); }
                catch (Exception e) { commandShapeError = "looking up the game's console failed: " + e.Message; }
            }
            sh = commandShape;
            error = commandShapeError;
            return sh != null;
        }

        static CommandShape FindCommandShapes(out string error)
        {
            error = null;
            var asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Assembly-CSharp");
            if (asm == null) { error = "the game assembly was not found"; return null; }
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }

            const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            FieldInfo SelfInstance(Type t) => t.GetFields(Static).SingleOrDefaultSafe(f => f.FieldType == t);

            var runs = new List<(MethodInfo m, FieldInfo self, Type client)>();
            foreach (var t in types)
            {
                if (t.IsGenericTypeDefinition) continue;
                foreach (var m in t.GetMethods(Inst | BindingFlags.DeclaredOnly))
                {
                    var ps = m.GetParameters();
                    if (m.ReturnType != typeof(bool) || ps.Length != 3 || ps[0].ParameterType != typeof(string)) continue;
                    if (!ps[2].IsOut || ps[2].ParameterType != typeof(List<string>).MakeByRefType()) continue;
                    if (!AllFields(ps[1].ParameterType).Any(f => f.FieldType.Name == "CSteamID")) continue;
                    var self = SelfInstance(t);
                    if (self != null) runs.Add((m, self, ps[1].ParameterType));
                }
            }
            if (runs.Count != 1) { error = $"the game's console runner was {(runs.Count == 0 ? "not found" : "not unique")} (game update?)"; return null; }
            var clientType = runs[0].client;
            var listType = typeof(List<>).MakeGenericType(clientType);

            var lists = new List<(MethodInfo m, FieldInfo self)>();
            foreach (var t in types)
            {
                if (t.IsGenericTypeDefinition) continue;
                var self = SelfInstance(t);
                if (self == null) continue;
                foreach (var m in t.GetMethods(Inst | BindingFlags.DeclaredOnly))
                    if (m.ReturnType == listType && m.GetParameters().Length == 0) lists.Add((m, self));
            }
            if (lists.Count != 1) { error = $"the game's client list was {(lists.Count == 0 ? "not found" : "not unique")} (game update?)"; return null; }
            var shape = new CommandShape { Run = runs[0].m, RunnerInstance = runs[0].self, Clients = lists[0].m, ClientsInstance = lists[0].self };

            // sending a packet to the client, and the console reply packet
            var sends = AllMethods(clientType).Where(m =>
            {
                var ps = m.GetParameters();
                return m.ReturnType == typeof(void) && ps.Length == 2 && ps[0].ParameterType.IsAbstract && ps[0].ParameterType.IsClass && ps[1].ParameterType == typeof(int);
            }).ToList();
            if (sends.Count != 1) { shape.ReplyError = "the game's send-to-client method was not unique (game update?)"; return shape; }
            var packetType = sends[0].GetParameters()[0].ParameterType;
            var replies = new List<ConstructorInfo>();
            foreach (var t in types)
            {
                if (t.IsAbstract || !packetType.IsAssignableFrom(t)) continue;
                var ctor = t.GetConstructor(Inst, null, new[] { typeof(string), typeof(bool) }, null);
                if (ctor == null) continue;
                try
                {
                    var probe = ctor.Invoke(new object[] { "", false });
                    var id = t.GetMethods(Inst).FirstOrDefault(m => m.GetParameters().Length == 0 && m.ReturnType.IsEnum && m.ReturnType.Name == "EnumNetPackageId");
                    if (id != null && id.Invoke(probe, null)?.ToString() == "ConsoleCmdClient") replies.Add(ctor);
                }
                catch { }
            }
            if (replies.Count != 1) { shape.ReplyError = $"the game's console reply packet was {(replies.Count == 0 ? "not found" : "not unique")} (game update?)"; return shape; }
            shape.Send = sends[0];
            shape.Reply = replies[0];
            return shape;
        }

        static T SingleOrDefaultSafe<T>(this IEnumerable<T> items, Func<T, bool> match) where T : class
        {
            T found = null;
            foreach (var x in items)
            {
                if (!match(x)) continue;
                if (found != null) return null;
                found = x;
            }
            return found;
        }
    }
}
