using Voxta.Modules.Empyrion.Configuration;

namespace Voxta.Modules.Empyrion.Bridge;

/// <summary>
/// Announces places for the pursued mission (<see cref="GameState.Sightings"/>), once per chat:
/// <list type="bullet">
/// <item>sellers of a mission item the player doesn't have enough of in reach (inventory and own ships);</item>
/// <item>the mission's hand-in point, only on arriving at its playfield;</item>
/// <item>nothing on the playfield where the mission was just picked up (the new-mission event covers that).</item>
/// </list>
/// Places known on arrival are part of the arrival event, which waits a few seconds for them if needed.
/// </summary>
public sealed class SightingAnnouncer
{
    /// <summary>How long an arrival waits for the sightings of the new playfield.</summary>
    public static readonly TimeSpan HoldArrival = TimeSpan.FromSeconds(8);
    /// <summary>How long after arriving the hand-in point still counts as found on arrival.</summary>
    public static readonly TimeSpan ArrivalWindow = TimeSpan.FromSeconds(20);

    private readonly HashSet<string> _announced = new();
    /// <summary>Mission key → playfield it was picked up on, until the player leaves it.</summary>
    private readonly Dictionary<string, string?> _pickedUp = new();
    private readonly List<GameEvent> _held = new();
    private DateTimeOffset _heldAt, _arrivedAt = DateTimeOffset.MinValue;

    private static bool IsArrival(GameEvent e) => e.Id is "playfield_changed" or "player_joined";
    private static bool Open(GameState s) => s.PursuingStatus is "open" or "locked";
    private static bool Ready(GameState s) => s.Sightings != null && s.SightingsPlayfield == s.Playfield;
    private static string MissionOf(string sightingKey) => sightingKey.Split('|')[0];

    private IEnumerable<Sighting> Fresh(GameState state) => state.Sightings!.Where(s =>
        !_announced.Contains(s.Key) && !(_pickedUp.TryGetValue(MissionOf(s.Key), out var where) && where == state.Playfield));

    /// <summary>The mission items whose amount in reach decides whether a new seller is worth a mention.</summary>
    public IReadOnlyList<MissionNeed> ToCount(GameState? state)
    {
        if (state == null || !Open(state) || !Ready(state) || state.PursuingProgress == null) return [];
        var sold = Fresh(state).SelectMany(s => s.Sells).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return state.PursuingProgress.Where(p => p.Have < p.Need.Count && sold.Contains(p.Need.Item)).Select(p => p.Need).ToList();
    }

    /// <summary>This poll's events with the sightings added (and arrivals held back or released).</summary>
    /// <param name="inReach">Internal item name → amount in reach, for <see cref="ToCount"/>; missing = unknown.</param>
    public List<GameEvent> Process(GameState? prev, GameState? state, List<GameEvent> events, bool firstPoll,
        IReadOnlyDictionary<string, int> inReach, DateTimeOffset now, GameEventConfig? config = null)
    {
        config ??= GameEventConfig.Default;
        if (state == null) return Release(events);

        if (!firstPoll && prev?.OpenMissions is { } before && state.OpenMissions is { } open)
            foreach (var m in open.Where(m => before.All(b => b.Key != m.Key)))
                _pickedUp[m.Key] = state.Playfield;
        foreach (var gone in _pickedUp.Where(p => p.Value != state.Playfield).Select(p => p.Key).ToList())
            _pickedUp.Remove(gone);

        if (firstPoll)
        {
            foreach (var s in state.Sightings ?? []) _announced.Add(s.Key);
            return events;
        }

        if (events.Any(IsArrival))
        {
            _arrivedAt = now;
            if (Open(state) && !Ready(state))
            {
                _held.Clear();
                _held.AddRange(events.Where(IsArrival));
                _heldAt = now;
                return events.Where(e => !IsArrival(e)).ToList();
            }
        }
        if (_held.Count > 0)
        {
            if (Open(state) && !Ready(state) && now - _heldAt < HoldArrival) return events;
            events = Release(events);
        }
        if (!Open(state) || !Ready(state)) return events;

        var found = Found(state, inReach, now - _arrivedAt <= ArrivalWindow);
        var mode = config.ModeOf("wanted_sighting");
        if (found == null || mode == GameEventSettings.Off) return events;
        var speak = mode == GameEventSettings.On;

        var at = events.FindIndex(IsArrival);
        if (at >= 0)
        {
            var arrival = events[at];
            events = [.. events];
            events[at] = arrival with
            {
                Description = $"{arrival.Description} {found}" + (speak ? " Mention that as part of the arrival comment, in one go." : ""),
                Important = arrival.Important || speak,
                Urgent = speak, // not to be lost to the reaction cooldown
            };
            return events;
        }
        events.Add(new GameEvent("WantedSighting",
            found + (speak ? " Tell the player briefly, as something that just showed up on the scanner." : ""),
            speak, Id: "wanted_sighting") { Urgent = true });
        return events;
    }

    private List<GameEvent> Release(List<GameEvent> events)
    {
        if (_held.Count == 0) return events;
        List<GameEvent> all = [.. _held, .. events];
        _held.Clear();
        return all;
    }

    /// <summary>One sentence for all new places, or null. Marks what it mentions as announced.</summary>
    private string? Found(GameState state, IReadOnlyDictionary<string, int> inReach, bool arriving)
    {
        var lacking = (state.PursuingProgress ?? [])
            .Where(p => p.Have < p.Need.Count && inReach.TryGetValue(p.Need.Item, out var n) && n < p.Need.Count)
            .GroupBy(p => p.Need.Item, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Need.Name, StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>();
        foreach (var s in Fresh(state).OrderByDescending(s => s.HandIn).ThenBy(s => s.Locked != null).ToList())
        {
            var sells = s.Sells.Where(lacking.ContainsKey).Select(i => lacking[i]).ToList();
            if (s.HandIn ? !arriving : sells.Count == 0) continue;
            _announced.Add(s.Key);
            var who = $"'{s.Poi}'{(s.Faction != null ? $" ({s.Faction})" : "")}";
            parts.Add(s.HandIn
                ? $"{who}, where the pursued mission is handed in"
                : $"{who}, which sells {string.Join(" and ", sells)}{(s.Locked != null ? $" (not to the player yet: {s.Locked})" : "")}");
        }
        if (parts.Count == 0) return null;
        var more = parts.Count > 3 ? $"; and {parts.Count - 3} more such places" : "";
        return $"For the pursued mission, the sensors have on {state.Playfield}: {string.Join("; ", parts.Take(3))}{more}.";
    }
}
