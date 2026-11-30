using System.Collections.Generic;
using System.Linq;

namespace VoxtaBridge
{
    /// <summary>
    /// POST /status-effect (dedi) → "status-effect" request → the player's playfield server runs the game's <c>se</c> console
    /// command for the player (<see cref="GameInternals.RunAsPlayer"/>): <c>action=list</c> (the effects the game has on
    /// record) or <c>action=remove&amp;effect=&lt;name&gt;</c> (ends one effect, like a med item curing it). Removing is a
    /// development tool for now (DevWriteTools): the feature that uses it takes the treating item first.
    /// </summary>
    public partial class BridgeMod
    {
        static (int, string) HandleStatusEffect(string body)
        {
            var f = Form.Parse(body);
            var action = (f.Get("action") ?? "list").Trim().ToLowerInvariant();
            var command = StatusEffectCommand.Build(action, f.Get("effect"));
            if (command == null) return (400, Error("'action' must be list, add or remove; add and remove need 'effect' (a status effect name)."));
            if (action != "list" && !config.DevWriteTools)
                return (403, Error("Adding or removing status effects directly is a development tool and is switched off (DevWriteTools=false)."));
            DediPlayer who;
            string why;
            lock (sync) who = PickPlayer(f.Get("player"), out why);
            if (who == null) return (409, Error(why));
            var (code, json, player) = ForwardToPlayfield("status-effect", who.SteamId, ("command", command), ("steam", who.SteamId));
            if (player != null) Log($"status-effect {command} for {player.Name} -> {(json.Length > 300 ? json.Substring(0, 300) : json)}");
            return (code, json);
        }

        /// <summary>Playfield server.</summary>
        static string ExecuteStatusEffect(Dictionary<string, string> req)
        {
            var command = req.Get("command") ?? "";
            // only what the dedi built (a second check: the runner itself has no permission check)
            if (!StatusEffectCommand.Allowed(command)) return Error("Command not allowed.");
            var steam = req.Get("steam") ?? "";
            var eid = int.TryParse(req.Get("player"), out var e) ? e : 0;
            if (command != "se -l")
            {
                // adding/removing acts on the client's own player: the client runs it, as after an admin's permission check
                var sent = GameInternals.SendToClient(steam, eid, command, Unverified);
                if (sent != null) return Error(sent);
                return new Json().Obj().Prop("ok", true).Prop("command", command).Prop("sent", "to the player's client").EndObj().ToString();
            }
            var output = GameInternals.RunAsPlayer(steam, eid, command, Unverified, out var error);
            if (output == null) return Error(error);
            var json = new Json().Obj().Prop("ok", true).Prop("command", command).Key("output").Arr();
            foreach (var line in output.Take(200)) json.Val(line);
            return json.EndArr().EndObj().ToString();
        }
    }
}
