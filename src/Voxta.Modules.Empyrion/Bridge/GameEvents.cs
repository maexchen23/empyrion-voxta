using Voxta.Modules.Empyrion.Configuration;

namespace Voxta.Modules.Empyrion.Bridge;

/// <summary>Something that happened between two polls.</summary>
/// <param name="Name">Short event id, e.g. <c>LowOxygen</c>.</param>
/// <param name="Description">What happened, written for the character.</param>
/// <param name="Important">True: the character should react out loud. False: it only needs to know.</param>
/// <param name="MissionKey">For new-mission events: the mission, so the description can be completed (what is in reach).</param>
/// <param name="Id">The settings id (e.g. <c>fuel_low</c>) the hidden watches match on.</param>
public sealed record GameEvent(string Name, string Description, bool Important, string? MissionKey = null, string? Id = null)
{
    /// <summary>A warning that is worthless later: spoken without waiting for the reaction cooldown.</summary>
    public bool Urgent { get; init; }
    /// <summary>Only a note, even when its setting says to speak.</summary>
    public bool Quiet { get; init; }
}

/// <summary>
/// Smooths over two gaps in the game's "which ship is the player in":
/// <list type="bullet">
/// <item>A warp: on the new playfield the player is briefly on no structure until the ship arrives there too, which
/// would read as "left the ship, now on foot" and then "boarded the ship". Only then (ship gone and the playfield
/// changed) the last ship state is kept, for at most <see cref="HoldFor"/>.</item>
/// <item>Leaving the pilot seat: the game reports no structure for a moment, and the bridge falls back to "standing on"
/// the ship. Standing on (or in) the ship the player was aboard counts as still aboard; leaving it (standing on nothing
/// or on something else) is the exit. So getting out of the seat is no event, and being thrown out of a moving ship
/// becomes "left" once it has moved away.</item>
/// </list>
/// On the same playfield a missing ship is a real exit and shows at once.
/// </summary>
public sealed class WarpSmoother
{
    public static readonly TimeSpan HoldFor = TimeSpan.FromSeconds(60);

    private GameState? _lastInShip;
    private DateTimeOffset? _lostAt;

    /// <summary>The state to show and diff: <paramref name="raw"/>, or it with the held ship while a warp may be running.</summary>
    public GameState? Apply(GameState? raw, DateTimeOffset now)
    {
        if (raw == null) { Reset(); return null; }
        if (raw.InShip) { _lastInShip = raw; _lostAt = null; return raw; }
        if (_lastInShip == null) return raw;
        if (raw.Standing && raw.ShipName != null && raw.ShipName == _lastInShip.ShipName && raw.Playfield == _lastInShip.Playfield)
            return raw with { Standing = false, IsPilot = false }; // still on the ship they were aboard: aboard
        if (raw.Playfield == _lastInShip.Playfield) { Reset(); return raw; } // same playfield: really got out
        _lostAt ??= now;
        if (now - _lostAt.Value > HoldFor) { Reset(); return raw; }
        var held = _lastInShip;
        return raw with
        {
            ShipName = held.ShipName, ShipType = held.ShipType, IsPilot = held.IsPilot,
            ShipFuel = held.ShipFuel, ShipFuelMax = held.ShipFuelMax, ShipOxygen = held.ShipOxygen, ShipOxygenMax = held.ShipOxygenMax,
            ShipPentaxid = held.ShipPentaxid, ShipPentaxidMax = held.ShipPentaxidMax, ShieldActive = held.ShieldActive, Powered = held.Powered,
            DockedTo = held.DockedTo, Landed = held.Landed,
        };
    }

    private void Reset() { _lastInShip = null; _lostAt = null; }
}

/// <summary>
/// Compares two polls and names what changed. Only crossings count (a tank that was already empty when
/// the chat started is not an event), so the character is not told the same thing every poll. Every event carries its
/// settings id; <see cref="GameEventConfig.Apply"/> (the hidden watches) decides announced, silent or dropped.
/// </summary>
public static class GameEvents
{
    /// <param name="prev">State of the previous poll; null when the player was offline or this is the first poll.</param>
    /// <param name="next">State now; null when the player is offline.</param>
    /// <param name="firstPoll">True for the first poll of a chat: nothing is reported, the context covers it.</param>
    /// <param name="config">Modes and thresholds from the settings; null = defaults.</param>
    /// <summary>
    /// "Items ready" for the pursued mission: every wanted item is in reach (inventory, the ship and own structures nearby),
    /// counted by the caller. Null while something is missing or when the setting is Off. Hand-ins check the player's
    /// inventory, so the text says what still has to be moved there.
    /// </summary>
    public static GameEvent? ItemsReady(string missionLine, IReadOnlyList<(MissionNeed Need, int InInventory, int InReach)> rows,
        GameEventConfig? config = null)
    {
        config ??= GameEventConfig.Default;
        var mode = config.ModeOf("pursued_items_ready");
        if (mode == GameEventSettings.Off || rows.Count == 0 || rows.Any(r => r.InReach < r.Need.Count)) return null;
        static string N(int v) => v.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        var toMove = rows.Where(r => r.InInventory < r.Need.Count).ToList();
        var text = $"Everything the pursued mission wants is in reach now: {missionLine}.";
        text += toMove.Count == 0
            ? " All of it is in the player's inventory: ready to hand in."
            : " To hand it in, the items must be in the player's inventory; still to move there: " +
              string.Join(", ", toMove.Select(r => $"{N(r.Need.Count - r.InInventory)} {r.Need.Name}")) +
              (mode == GameEventSettings.On ? ". Offer to move them (empyrion_transfer_items)." : ".");
        return new GameEvent("PursuedItemsReady", text, mode == GameEventSettings.On, Id: "pursued_items_ready");
    }

    /// <summary>Combat events held back by the reaction cooldown are spoken later, up to this old; then they become notes.</summary>
    public static readonly TimeSpan HoldFor = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Combat events (POI story, back at a POI, summary, low ammo, status report, untreated affliction) that would only be
    /// told silently because another event was spoken a moment ago are held instead and come back once the cooldown is
    /// over (oldest first); after <see cref="HoldFor"/> they go out as notes. Other events are passed through unchanged.
    /// </summary>
    /// <returns>The events to deliver now.</returns>
    public static List<GameEvent> HoldForCooldown(List<GameEvent> events, List<(GameEvent Event, DateTimeOffset Since)> held, bool cooledDown,
        DateTimeOffset now)
    {
        var deliver = new List<GameEvent>();
        // held too long: a note now
        foreach (var h in held.Where(h => now - h.Since > HoldFor).ToList())
        {
            held.Remove(h);
            deliver.Add(h.Event with { Important = false });
        }
        if (cooledDown && held.Count > 0)
        {
            deliver.AddRange(held.Select(h => h.Event));
            held.Clear();
        }
        foreach (var e in events)
        {
            if (!cooledDown && e.Important && !e.Urgent && e.Id != null && GameEventSettings.CombatIds.Contains(e.Id)) held.Add((e, now));
            else deliver.Add(e);
        }
        return deliver;
    }

    /// <summary>What gets spoken of this poll's events: the important ones once the cooldown is over, urgent ones always.</summary>
    public static List<GameEvent> ToSpeak(IReadOnlyList<GameEvent> events, bool cooledDown) =>
        events.Where(e => e.Important && (cooledDown || e.Urgent)).ToList();

    public static List<GameEvent> Diff(GameState? prev, GameState? next, bool firstPoll = false, GameEventConfig? config = null)
    {
        config ??= GameEventConfig.Default;
        return config.Apply(Raw(prev, next, firstPoll, config));
    }

    private static List<GameEvent> Raw(GameState? prev, GameState? next, bool firstPoll, GameEventConfig config)
    {
        var events = new List<GameEvent>();
        if (firstPoll) return events;

        if (prev == null && next != null)
        {
            events.Add(new("PlayerJoined", $"{next.Player} joined the game, on {next.Playfield}.", true, Id: "player_joined"));
            return events;
        }
        if (prev != null && next == null)
        {
            events.Add(new("PlayerLeft", $"{prev.Player} left the game.", false, Id: "player_left"));
            return events;
        }
        if (prev == null || next == null) return events;

        ThreatEvents(prev, next, config, events);
        CombatEvents(prev, next, config, events);

        if (prev.Playfield != next.Playfield && next.Playfield != null)
        {
            var warped = prev.InShip && next.InShip && prev.ShipName == next.ShipName;
            var desc = warped ? $"Warped aboard the {next.ShipType} '{next.ShipName}' to {next.Playfield}" : $"Arrived at {next.Playfield}";
            if (next.PlayfieldType != null) desc += $" ({next.PlayfieldType})";
            if (next.System != null && next.System != prev.System) desc += $" in the {next.System} system";
            desc += $", coming from {prev.Playfield}.";
            if (next.Pvp == true && prev.Pvp != true) desc += " This is a PvP zone: other players can attack.";
            events.Add(new("PlayfieldChanged", desc, true, Id: "playfield_changed"));
        }

        var sameShip = prev.InShip && next.InShip && prev.ShipName == next.ShipName;
        if (prev.InShip && !sameShip)
            events.Add(new("LeftStructure", $"Left the {TypeWord(prev.ShipType)} '{prev.ShipName}'{(next.InShip ? "" : ", now on foot")}.", false, Id: "left_structure"));
        if (next.InShip && !sameShip)
            events.Add(new("EnteredStructure", $"Entered the {TypeWord(next.ShipType)} '{next.ShipName}'{(next.IsPilot ? " and took the controls" : "")}.", false, Id: "entered_structure"));
        if (sameShip && !prev.IsPilot && next.IsPilot)
            events.Add(new("TookControls", $"Took the controls of the {TypeWord(next.ShipType)} '{next.ShipName}'.", false, Id: "took_controls"));
        if (sameShip && prev.IsPilot && !next.IsPilot)
            events.Add(new("LeftPilotSeat", $"Left the pilot seat of the {TypeWord(next.ShipType)} '{next.ShipName}', still aboard.", false, Id: "left_pilot_seat"));

        Level(events, config, "health", "health", null, prev.Health, prev.HealthMax, next.Health, next.HealthMax, next.Player,
            next.Combat?.LastDeathAgoS is < 30 ? next.Combat.LastKiller : null, next.Combat?.Healing == true);
        DeathCause(prev, next, events);
        Level(events, config, "suit_oxygen", "suit oxygen", null, prev.Oxygen, prev.OxygenMax, next.Oxygen, next.OxygenMax, next.Player);
        Level(events, config, "food", "food", null, prev.Food, prev.FoodMax, next.Food, next.FoodMax, next.Player);

        // Ship tanks and shield: only while the player stays on the same ship.
        if (sameShip)
        {
            Level(events, config, "fuel", "fuel tank", next.ShipName, prev.ShipFuel, prev.ShipFuelMax, next.ShipFuel, next.ShipFuelMax, next.Player);
            Level(events, config, "ship_oxygen", "oxygen tank", next.ShipName, prev.ShipOxygen, prev.ShipOxygenMax, next.ShipOxygen, next.ShipOxygenMax, next.Player);
            Level(events, config, "pentaxid", "pentaxid tank", next.ShipName, prev.ShipPentaxid, prev.ShipPentaxidMax, next.ShipPentaxid, next.ShipPentaxidMax, next.Player);

            // the game drops a docked ship's shield: not worth a warning
            if (prev.ShieldActive == true && next.ShieldActive == false && next.DockedTo == null)
                events.Add(new("ShieldDown", $"The shield of '{next.ShipName}' went down.", true, Id: "shield_down"));
        }

        if (prev.PursuingLine != null && prev.PursuingStatus is "open" or "locked" && next.PursuingStatus == "done")
            events.Add(new("PursuedMissionDone", $"The pursued mission is done: {next.PursuingLine}.", true, Id: "pursued_mission_done"));

        // new trader missions: only against a known earlier list (the first list of a chat is the baseline)
        if (prev.OpenMissions is { } before && next.OpenMissions is { } now)
        {
            var known = before.Select(m => m.Key).ToHashSet();
            foreach (var m in now.Where(m => !known.Contains(m.Key)))
            {
                if (m.Kind is "job" or "scan")
                {
                    // a job (beacon, ship in distress) after the first talk, or a probe scan here: the items go into the
                    // player's inventory for the hand-in / the scanning table, so the character offers to get them there
                    var speakJob = config.ModeOf("new_job") == GameEventSettings.On;
                    var what = m.Kind == "scan" ? $"The ship's sensors register unresolved anomalies: {m.Line}." : $"The player just took on a job: {m.Line}.";
                    events.Add(new("NewJob", what + (speakJob
                        ? " Tell the player briefly. The items have to be in the player's inventory, so offer to move them there " +
                          "(empyrion_transfer_items), or to craft them (empyrion_craft) if none are in reach."
                        : ""), speakJob, m.Key, "new_job"));
                    continue;
                }
                var factory = m.Kind == "factory";
                var id = factory ? "new_factory_mission" : "new_trader_mission";
                var speak = config.ModeOf(id) == GameEventSettings.On;
                events.Add(new(factory ? "NewFactoryMission" : "NewTraderMission",
                    $"The player just got a new {(factory ? "factory" : "trader")} mission: {m.Line}." +
                    (speak ? " Mention it briefly; empyrion_pursue_quest keeps track of it if they want." : ""), speak, m.Key, id));
            }
            // gone from the open list = handed in (missions can't be dropped); the pursued one has its own event
            var open = now.Select(m => m.Key).ToHashSet();
            foreach (var m in before.Where(m => !open.Contains(m.Key) && !m.Pursued))
            {
                if (m.Kind is "job" or "scan")
                {
                    // a scan row also goes away when the player leaves the sector: done only if the sector says so
                    if (m.Kind == "scan" && !(next.Sector is { Scan.Done: true } here && m.Key == $"scan-{here.Playfield}#1")) continue;
                    var speakDone = config.ModeOf("job_done") == GameEventSettings.On;
                    events.Add(new("JobDone", m.Kind == "scan"
                        ? $"The player finished the probe scan at {m.Where ?? m.Line}."
                        : $"The player finished the job for {m.Where ?? m.Line}.", speakDone, Id: "job_done"));
                    continue;
                }
                var factory = m.Kind == "factory";
                var where = m.Where ?? m.Line;
                var desc = factory
                    ? $"The player completed the factory mission for {where}{(m.FollowUp ? "" : "; its trades are unlocked now")}."
                    : $"The player completed the job for {where}.";
                events.Add(new(factory ? "FactoryMissionDone" : "TraderMissionDone", desc, true,
                    Id: factory ? "factory_mission_done" : "trader_mission_done"));
            }
        }

        // Delivery jobs (mining sites): a job the player hasn't done shows up on the playfield they arrived at. Framed as
        // a broadcast on the local channel, so the character may bring it up before the player talked to the NPC.
        if (prev.SiteJobs is { } jobsBefore && next.SiteJobs is { } jobsNow)
            foreach (var job in jobsNow.Where(j => !j.Done && jobsBefore.All(b => b.Key != j.Key)))
            {
                var speak = config.ModeOf("mining_site_job") == GameEventSettings.On;
                events.Add(new("MiningSiteJob",
                    $"On the local channel, the {job.Where} is broadcasting a job: they want {job.NeedsText} in their '{job.Container}' " +
                    $"container, for {job.RewardText}{(job.Rep != null ? $" (they only deal with {job.Rep} standing or better)" : "")}." +
                    (speak ? " Tell the player about it like a broadcast you just picked up." : ""),
                    speak, "site:" + job.Key, "mining_site_job"));
            }

        // Arrival in a sector: what the ship picks up there, not what the game knows. The sector's own report (the PDA shows
        // it to the player on the first visit) and NPCs on the local channel calling for help. Both read as transmissions
        // the character just picked up. (Probe scans come as jobs, see NewJob.)
        if (next.Sector is { } sector && sector.Playfield == next.Playfield && prev.Sector?.Playfield != sector.Playfield && prev.Sector != null)
        {
            var briefingOn = config.ModeOf("sector_briefing");
            if (briefingOn != GameEventSettings.Off)
            {
                var parts = new List<string>();
                if (sector.FirstVisit && sector.Briefing != null)
                    parts.Add($"Arriving in {sector.Playfield}, the ship picked up the sector's {(sector.BriefingKind is "science" or "security" ? sector.BriefingKind + " " : "")}" +
                              $"report: \"{sector.Briefing}\"");
                if (parts.Count > 0)
                {
                    var speak = briefingOn == GameEventSettings.On;
                    events.Add(new("SectorBriefing", string.Join(" ", parts) + (speak ? " Pass it on to the player in your own words, briefly." : ""),
                        speak, Id: "sector_briefing"));
                }
            }
        }
        if (prev.Sector is { } sectorBefore && next.Sector is { } sectorNow && sectorNow.Playfield == next.Playfield)
            foreach (var call in sectorNow.Calls.Where(c => !c.Done && (sectorBefore.Playfield != sectorNow.Playfield || sectorBefore.Calls.All(b => b.Key != c.Key))))
            {
                var mode = config.ModeOf("help_call");
                if (mode == GameEventSettings.Off) break;
                var speak = mode == GameEventSettings.On;
                events.Add(new("HelpCall",
                    $"On the local channel, the {call.Where} is calling for help: \"{call.Plea}\"" +
                    (speak ? " Tell the player about the call like a transmission you just picked up; they'd have to go and talk to them." : ""),
                    speak, "help:" + call.Key, "help_call"));
            }

        FightEvents(prev, next, config, events);
        TimedEvents(prev, next, config, events);

        // Mining contracts. New: a refinery's offer row for the player changed (it changes with every contract given; moving
        // the token between the inventory and containers doesn't touch it). Handed in: a contract token left the inventory
        // and the credits rose by at least its pay (moving it into a container doesn't pay).
        if (prev.ContractOffers is { } offersBefore && next.ContractOffers is { } offersNow)
        {
            var was = offersBefore.ToDictionary(o => o.Key, o => o.Value);
            foreach (var o in offersNow.Where(o => !was.TryGetValue(o.Key, out var v) || v != o.Value))
            {
                var gained = next.HeldContracts?.FirstOrDefault(h => h.Count > (prev.HeldContracts?.FirstOrDefault(p => p.Token == h.Token)?.Count ?? 0));
                var what = gained is null ? "a mining contract" : $"{gained.Name} for {gained.Faction}: {gained.Wants} for {gained.Credits.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} credits";
                var speak = config.ModeOf("new_mining_contract") == GameEventSettings.On;
                events.Add(new("NewMiningContract",
                    $"The player just took {what}{(o.Where is { } w ? $" at {w}" : "")}." +
                    (speak ? " Mention it briefly; empyrion_mining_contracts with mine=yes shows how much of the ore is in reach." : ""),
                    speak, Id: "new_mining_contract"));
            }
        }
        if (prev.HeldContracts is { } heldBefore && next.HeldContracts is { } heldNow && prev.Credits is { } c0 && next.Credits is { } c1)
            foreach (var h in heldBefore)
            {
                var left = h.Count - (heldNow.FirstOrDefault(x => x.Token == h.Token)?.Count ?? 0);
                if (left <= 0 || c1 - c0 < h.Credits) continue;
                events.Add(new("MiningContractDone",
                    $"The player handed in {h.Name} for {h.Faction}: {h.Credits.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} credits and {h.Reputation.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} {h.Faction} reputation.",
                    config.ModeOf("mining_contract_done") == GameEventSettings.On, Id: "mining_contract_done"));
            }

        // new ships and bases: each id once (the bridge lists it for a minute)
        var knownNew = prev.NewStructures.Select(n => n.Id).ToHashSet();
        foreach (var n in next.NewStructures.Where(n => !knownNew.Contains(n.Id)))
        {
            if (n.Kind == "blueprint")
                events.Add(new("NewStructure", $"A new {TypeWord(n.Type)} '{n.Name}' was spawned from a blueprint.", true, Id: "new_structure"));
            else
                events.Add(new("StarterPlaced", $"A starter block for a new {TypeWord(n.Type)} was placed ('{n.Name}').", true, Id: "starter_placed"));
        }

        return events;
    }

    /// <summary>New turret warnings from the bridge.</summary>
    private static void ThreatEvents(GameState prev, GameState next, GameEventConfig config, List<GameEvent> events)
    {
        static string N(int v) => v.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        var known = prev.Threats.Select(t => t.Key).ToHashSet();
        var speak = config.ModeOf("turret_warning") == GameEventSettings.On;
        var speakDrones = config.ModeOf("drone_warning") == GameEventSettings.On;
        foreach (var t in next.Threats.Where(t => !known.Contains(t.Key)))
        {
            if (t.Drones > 0)
            {
                var drones = t.Drones == 1 ? "1 drone" : $"{t.Drones} drones";
                events.Add(new("DroneWarning",
                    $"{drones} of the hostile faction {t.Faction} approaching, the nearest {N(t.Distance)} m away." +
                    (speakDrones ? $" Call it out at once, very briefly, like \"{drones} approaching!\"." : ""),
                    speakDrones, Id: "drone_warning") { Urgent = true });
                continue;
            }
            var what = $"the hostile {t.Faction} {(t.Vessel ? "vessel" : "structure")} '{t.Name}'";
            if (t.Others > 0) what += $" (and {t.Others} more armed structures of that base around it)";
            var when = t.EtaS <= 0
                ? $"The player is within reach of the turrets of {what}"
                : $"On the current course the player is within reach of the turrets of {what} in about {t.EtaS} seconds";
            events.Add(new("TurretWarning",
                $"{when}: {N(t.Distance)} m away now, longest turret range about {N(t.Range)} m." +
                (speak ? " Warn the player at once in one short sentence; if they said they are attacking it, just confirm they are closing in." : ""),
                speak, Id: "turret_warning") { Urgent = true });
        }
    }

    /// <summary>
    /// The killer, when the bridge names one after the death line already went out (the death shows up as health 0,
    /// the killer comes with the combat data a moment later): a note only, under the death's own setting.
    /// </summary>
    private static void DeathCause(GameState prev, GameState next, List<GameEvent> events)
    {
        if (next.Combat is not { LastKiller: { } killer, LastDeathAgoS: < 60 } c) return;
        if (prev.Combat is { LastKiller: not null, LastDeathAgoS: { } before } && before <= c.LastDeathAgoS) return; // the same death
        if (events.Any(e => e.Id == "health_empty")) return; // this poll's death line names the killer already
        events.Add(new("DeathCause", $"{next.Player} was killed by {killer}.", false, Id: "health_empty") { Quiet = true });
    }

    /// <summary>
    /// A status report during a long POI run, at kill milestones of the POI's total: every 50 when the character has been
    /// quiet for 60 s, the 25s in between when quiet for 120 s. Checked only when the total passes a milestone
    /// (<paramref name="killsBefore"/> → the stats' total); one passed while the character was talking is skipped.
    /// </summary>
    public static GameEvent? KillReport(PoiStats poi, int killsBefore, TimeSpan silence, GameEventConfig? config = null)
    {
        config ??= GameEventConfig.Default;
        var mode = config.ModeOf("kill_report");
        if (mode == GameEventSettings.Off || poi.Kills <= killsBefore) return null;
        var milestone = poi.Kills / 25 * 25;
        if (milestone <= killsBefore || milestone == 0) return null;
        var quietEnough = milestone % 50 == 0 ? silence >= TimeSpan.FromSeconds(60) : silence >= TimeSpan.FromSeconds(120);
        if (!quietEnough) return null;
        var text = $"Status report from the POI '{poi.Name}': {poi.KillsText()} so far, {GameState.Minutes(poi.TimeS)} there" +
                   $"{(poi.Deaths > 0 ? $", {poi.Deaths} death{(poi.Deaths == 1 ? "" : "s")}" : "")}, {(poi.CoreDown ? "the core is destroyed" : "the core is still up")}.";
        if (mode == GameEventSettings.On) text += " Give a brief status update in character (one sentence), e.g. the count and how it's going.";
        return new GameEvent("KillReport", text, mode == GameEventSettings.On, Id: "kill_report");
    }

    /// <summary>New ground combat events from the bridge (big enemies, POIs, low ammo): each key once.</summary>
    private static void CombatEvents(GameState prev, GameState next, GameEventConfig config, List<GameEvent> events)
    {
        if (next.Combat == null) return;
        var known = prev.Combat?.Events.Select(e => e.Key).ToHashSet() ?? [];
        foreach (var e in next.Combat.Events.Where(e => !known.Contains(e.Key)))
        {
            var speak = config.ModeOf(e.Kind) == GameEventSettings.On && !e.Quiet;
            events.Add(new(Pascal(e.Kind), e.Text + (speak ? e.Instruction : ""), speak, Id: e.Kind) { Urgent = e.Urgent, Quiet = e.Quiet });
        }
    }

    private static string Pascal(string id) =>
        string.Concat(id.Split('_').Where(p => p.Length > 0).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));

    /// <summary>"base", "capital vessel (CV)", … for an entity type BA/CV/SV/HV.</summary>
    public static string TypeWord(string? type) => type switch
    {
        "BA" => "base (BA)",
        "CV" => "capital vessel (CV)",
        "SV" => "small vessel (SV)",
        "HV" => "hover vessel (HV)",
        _ => type ?? "structure",
    };

    /// <summary>
    /// A vital or tank crossing one of its three levels downwards: the most severe enabled level crossed in this poll
    /// fires (empty, then low, then warning); a level re-arms when the value is back above it. Health "empty" is death.
    /// </summary>
    private static void Level(List<GameEvent> events, GameEventConfig config, string resource, string label, string? ship,
        double? pv, double? pmax, double? nv, double? nmax, string? player, string? killer = null, bool healing = false)
    {
        var before = GameState.Percent(pv, pmax);
        var now = GameState.Percent(nv, nmax);
        if (before is not { } b || now is not { } n) return;
        var t = config.ThresholdsOf(resource);
        foreach (var (level, threshold) in new[] { ("empty", t.Empty), ("low", t.Low), ("warning", t.Warning) })
        {
            var id = $"{resource}_{level}";
            if (!config.Enabled(id) || !(b > threshold && n <= threshold)) continue;
            // a med item is healing: health dips while taking hits are no news (death still is)
            if (healing && resource == "health" && level != "empty") return;
            var what = ship != null ? $"The {label} of '{ship}'" : $"The player's {label}";
            var text = (resource, level) switch
            {
                ("health", "empty") when n <= 0 => $"{player} died{(killer != null ? $", killed by {killer}" : "")}.",
                ("ship_oxygen", "empty") => $"The oxygen tank of '{ship}' is empty: the player is breathing from the suit's oxygen now.",
                (_, "empty") => n <= 0 ? $"{what} is empty." : $"Critical: {what} is down to {n:0}%.",
                (_, "low") => $"{what} is low: {n:0}%.",
                _ => $"Warning: {what} is at {n:0}%.",
            };
            events.Add(new(id, text, true, Id: id));
            return;
        }
    }

    // ----- scripted fights ------------------------------------------------------------------------------------------

    private static int CountOf(IReadOnlyDictionary<string, int>? blocks, FightInfo f)
    {
        if (blocks == null) return 0;
        var types = f.Waves.SelectMany(w => w.Types).Distinct();
        return types.Sum(t => blocks.TryGetValue(t, out var n) ? n : 0);
    }

    /// <summary>
    /// Fills in <see cref="FightInfo.Destroyed"/>: the targets (cores) the player destroyed since the fight started, from
    /// the playfield server's cumulative block counts. <paramref name="baselines"/> keeps the count at the start per fight.
    /// </summary>
    public static GameState WithFightProgress(GameState? prev, GameState next, Dictionary<string, int> baselines)
    {
        if (next.Fights is not { Count: > 0 } fights)
        {
            if (next.Fights != null) baselines.Clear();
            return next;
        }
        var list = new List<FightInfo>();
        foreach (var f in fights)
        {
            var now = CountOf(next.DestroyedBlocks, f);
            var before = prev?.Fights?.FirstOrDefault(p => p.Id == f.Id);
            if (!baselines.TryGetValue(f.Id, out var baseline))
                baselines[f.Id] = baseline = before == null && prev != null ? CountOf(prev.DestroyedBlocks, f) : now;
            // a new playfield process starts counting at 0: carry over what was counted so far
            if (now < baseline) baselines[f.Id] = baseline = -(before?.Destroyed ?? 0);
            list.Add(f with { Destroyed = Math.Max(0, now - baseline) });
        }
        foreach (var gone in baselines.Keys.Where(k => fights.All(f => f.Id != k)).ToList()) baselines.Remove(gone);
        return next with { Fights = list };
    }

    private static string Ships(FightWave w) =>
        w.Ships > 0 ? $"{w.Ships} {(w.What.Length > 0 ? w.What : "enemy")} ship{(w.Ships == 1 ? "" : "s")}" : $"{w.Targets} target{(w.Targets == 1 ? "" : "s")}";

    private static string Waves(FightInfo f) => f.Waves.Count == 1
        ? Ships(f.Waves[0])
        : $"{f.Waves.Count} waves: " + string.Join(", then ", f.Waves.Select(Ships));

    /// <summary>Scripted fights: started, a wave down (with what comes next), all down (with the next step).</summary>
    private static void FightEvents(GameState prev, GameState next, GameEventConfig config, List<GameEvent> events)
    {
        if (prev.Fights is not { } before || next.Fights is not { } now) return;
        var mode = config.ModeOf("space_fight");
        if (mode == GameEventSettings.Off) return;
        var speak = mode == GameEventSettings.On;
        foreach (var f in now)
        {
            var was = before.FirstOrDefault(b => b.Id == f.Id);
            if (f.State == "active" && was?.State != "active")
            {
                var first = f.Waves[0];
                events.Add(new("FightStarted",
                    $"A fight is starting: {Waves(f)}" +
                    (first.DelayS > 0 && first.Ships > 0 ? $"; the first wave arrives in about {first.DelayS} seconds" : "") + "." +
                    (f.StartMessage != null ? $" (The PDA says: \"{f.StartMessage}\")" : "") +
                    (speak ? " Warn the player briefly, like a tactical officer." : ""), speak, Id: "space_fight"));
                continue;
            }
            if (was == null) continue;
            int d0 = was.Destroyed ?? 0, d1 = f.Destroyed ?? 0;
            int c0 = f.Cleared(d0), c1 = f.Cleared(d1);
            if (c1 > c0 && c1 < f.Waves.Count)
            {
                var nextWave = f.Waves[c1];
                events.Add(new("FightWaveDown",
                    $"Wave {c1} of {f.Waves.Count} is down ({d1} of {f.Total} enemy cores destroyed). Next: {Ships(nextWave)}" +
                    (nextWave.DelayS > 0 ? $" in about {nextWave.DelayS} seconds" : "") +
                    (nextWave.Allies != null ? $"; {nextWave.Allies} ships will come to help" : "") + "." +
                    (speak ? " Say it in a sentence." : ""), speak, Id: "space_fight"));
            }
            else if (c1 > c0 && c1 >= f.Waves.Count || was.State == "active" && f.State == "completed" && c1 < f.Waves.Count)
                // all cores counted, or the game says the fight is done although we counted fewer (e.g. allies got some)
                events.Add(new("FightAllDown",
                    $"All enemy ships are down{(c1 >= f.Waves.Count ? $" ({f.Total} cores destroyed)" : "")}{(f.After != null && f.State == "active" ? $". Next: {f.After}" : "")}." +
                    (speak ? " Tell the player, briefly." : ""), speak, Id: "space_fight"));
        }
    }

    // ----- missions against the clock ---------------------------------------------------------------------------------

    private static readonly int[] TimeWarnings = [300, 120, 60];

    private static string Clock(long s) => s >= 60 ? $"{s / 60} min{(s % 60 >= 30 ? " 30 s" : "")}" : $"{s} s";

    /// <summary>Timed missions (the nebula's escape pods): started (with the probes it takes), warnings, progress, all done, time up.</summary>
    private static void TimedEvents(GameState prev, GameState next, GameEventConfig config, List<GameEvent> events)
    {
        if (next.Sector is not { Timed: { } now } sector || prev.Sector is not { } prevSector || prevSector.Playfield != sector.Playfield) return;
        var mode = config.ModeOf("timed_mission");
        if (mode == GameEventSettings.Off) return;
        var speak = mode == GameEventSettings.On;
        foreach (var t in now)
        {
            var was = prevSector.Timed?.FirstOrDefault(x => x.Key == t.Key);
            if (t.State == "active" && was?.State != "active" && t.LeftS is > 0 and var left)
            {
                var probes = sector.Scan is { Gated: not null } scan
                    ? $" Each one is found with a narrow-band scan on the ship's scanning table: {scan.Probes ?? 1} {scan.ProbeName} per scan, " +
                      $"{(scan.Probes ?? 1) * t.Total} in all. The probes have to be in the player's inventory: offer to move them there " +
                      "(empyrion_transfer_items), or to craft them (empyrion_craft) if there aren't enough."
                    : "";
                events.Add(new("TimedMissionStarted",
                    $"The clock is running on the {t.Npc}'s mission: {t.Total} to save, {Clock(left)} left.{probes}" +
                    (speak ? " Tell the player, briefly." : ""), speak, Id: "timed_mission"));
                continue;
            }
            if (was is not { State: "active" } || t.State != "active") continue;
            if (t.Count > was.Count && t.Count >= t.Total)
                events.Add(new("TimedMissionAllDone", $"All {t.Total} saved, with {Clock(t.LeftS ?? 0)} to spare. Next: return to the {t.Npc}.", speak, Id: "timed_mission"));
            else if (t.Count > was.Count)
                events.Add(new("TimedMissionProgress", $"{t.Count} of {t.Total} saved, {Clock(t.LeftS ?? 0)} left. Next: scan for the next one.", speak, Id: "timed_mission"));
            else if (was.LeftS is > 0 && t.LeftS == 0 && t.Count < t.Total)
                events.Add(new("TimedMissionTimeUp", $"Time is up on the {t.Npc}'s mission: {t.Count} of {t.Total} saved. Next: return to the {t.Npc}.", speak, Id: "timed_mission"));
            else if (t.Count < t.Total && was.LeftS is { } l0 && t.LeftS is { } l1 && TimeWarnings.FirstOrDefault(w => l0 > w && l1 <= w) is > 0 and var mark)
                events.Add(new("TimedMissionWarning", $"{Clock(mark)} left on the {t.Npc}'s mission, {t.Count} of {t.Total} saved.", speak, Id: "timed_mission"));
        }
    }
}
