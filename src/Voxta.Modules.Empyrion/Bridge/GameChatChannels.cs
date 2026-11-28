namespace Voxta.Modules.Empyrion.Bridge;

/// <summary>
/// Which of the player's own game chat messages go to the character, by channel. The bridge only lists the player's own
/// messages (filed under the sender the game reports, so other players can't talk to the character) and, on the private
/// channel, only whispers to themselves. One choice for multiplayer, one for single player (nobody else is around there).
/// </summary>
public static class GameChatChannels
{
    public const string Off = "off";
    public const string Private = "private";
    public const string PrivateAndGlobal = "private_global";
    public const string All = "all";

    public const string DefaultMultiplayer = Private;
    public const string DefaultSinglePlayer = PrivateAndGlobal;

    /// <summary>Is a message on <paramref name="channel"/> (the game's channel name) taken with this choice?</summary>
    public static bool Allows(string? choice, string channel) => (choice ?? "").Trim().ToLowerInvariant() switch
    {
        Off => false,
        PrivateAndGlobal => channel is "SinglePlayer" or "Global",
        All => channel is "SinglePlayer" or "Global" or "Faction" or "Alliance",
        _ => channel == "SinglePlayer", // "private" and anything unknown: the safe default
    };

    /// <summary>The choice for the bridge's mode (/status "mode": "SinglePlayer" in a single-player game).</summary>
    public static string For(string? mode, string? multiplayer, string? singlePlayer) =>
        mode == "SinglePlayer" ? singlePlayer ?? DefaultSinglePlayer : multiplayer ?? DefaultMultiplayer;

    /// <summary>The lines whose channel the choice allows.</summary>
    public static List<(long Seq, string Channel, string Text)> Filter(IEnumerable<(long Seq, string Channel, string Text)> lines, string choice) =>
        lines.Where(l => Allows(choice, l.Channel)).ToList();
}
