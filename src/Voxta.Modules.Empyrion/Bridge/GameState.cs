using System.Globalization;
using System.Text;

namespace Voxta.Modules.Empyrion.Bridge;

/// <summary>One item a mission wants: internal name, display name, count, token id for tokens.</summary>
public sealed record MissionNeed(string Item, string Name, int Count, int? TokenId = null);

/// <summary>One open trader mission: key = trader + mission number; kind "factory" (its trades wait for it) or "trader".</summary>
public sealed record OpenMission(string Key, string Kind, string Line, string? Where = null, bool FollowUp = false, bool Pursued = false,
    IReadOnlyList<MissionNeed>? Needs = null);

/// <summary>A ship or base that just came into being: kind "blueprint" (spawned from one) or "starter" (starter block placed).</summary>
/// <summary>A delivery job of a POI on the player's playfield (e.g. a mining site wants 6,000 Ilmenite Ore in its CargoDrop).</summary>
public sealed record SiteJob(string Key, string Where, IReadOnlyList<(string Item, string Name, long Count)> Needs, string Container,
    long Credits, bool Choice, string? Rep, bool Done)
{
    public string NeedsText => string.Join(" + ", Needs.Select(n => $"{n.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} {n.Name}"));
    public string RewardText => Credits > 0
        ? $"{Credits.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} credits{(Choice ? " or another reward of the player's choice" : "")}"
        : Choice ? "a reward of the player's choice" : "a reward";
}

/// <summary>
/// What the player's ship picks up in the current sector: the sector's warp-in report (kind "science", "security" or
/// "sector"; <paramref name="FirstVisit"/> = discovered just now), a probe-scan site, and NPCs calling for help nearby.
/// </summary>
public sealed record SectorInfo(string Playfield, string? Briefing, string? BriefingKind, bool FirstVisit, ScanSiteInfo? Scan,
    IReadOnlyList<HelpCallInfo> Calls, IReadOnlyList<TimedInfo>? Timed = null);

/// <summary>
/// A mission against the clock in this sector (RE2: the nebula's escape pods): state "active" or "done", the game time it
/// runs out at and now (seconds), how many of how many are done (crew rescued).
/// </summary>
public sealed record TimedInfo(string Key, string Npc, string State, long EndsAtS, long? NowS, long Count, long Total)
{
    public long? LeftS => NowS is { } now ? Math.Max(0, EndsAtS - now) : null;
}

/// <summary>One wave of a scripted fight: targets (cores) to destroy, ships that spawn, delay before it, PDA message.</summary>
public sealed record FightWave(int Targets, IReadOnlyList<string> Types, int Ships, string What, string? Allies, int DelayS, string? Message);

/// <summary>
/// A scripted fight the player is in (a PDA chapter: combat-site defense, bandit ambush, smuggler job): state "active",
/// "completed" or "stopped"; <paramref name="Destroyed"/> = targets the player destroyed since it started (filled in by the
/// module from the snapshot's block counts), null = unknown.
/// </summary>
public sealed record FightInfo(string Id, string Title, string State, string? StartMessage, string? After, IReadOnlyList<FightWave> Waves,
    int? Destroyed = null)
{
    public int Total => Waves.Sum(w => w.Targets);
    /// <summary>Waves fully cleared by the destroyed count.</summary>
    public int Cleared(int destroyed)
    {
        int sum = 0, n = 0;
        foreach (var w in Waves) { sum += w.Targets; if (destroyed >= sum) n++; else break; }
        return n;
    }
}

/// <summary>
/// A probe-scan site: the ship's scanning table resolves its anomalies with the named probe. Probes = how many (rolled by
/// the table on first use, worked out from its formula before that); ProbesMax when the roll can still change it. Gated = the
/// scan only works during a mission ("waiting" / "open"), e.g. the nebula's pod scans.
/// </summary>
public sealed record ScanSiteInfo(string? Label, string ProbeName, long? Probes, bool Done, long? ProbesMax = null, string? Gated = null)
{
    public string? CountText => Probes is not > 0 ? null
        : ProbesMax is { } max && max > Probes ? $"{Probes}-{max}" : Probes.ToString();
}

/// <summary>An NPC calling for help on the player's playfield (key = POI id). Specific = their exact need is known (after first contact).</summary>
public sealed record HelpCallInfo(string Key, string Where, string Plea, bool Specific, bool Done);

/// <summary>A mining contract token in the player's inventory: token id, name, faction, what it wants, the pay, how many.</summary>
public sealed record HeldContract(long Token, string Name, string Faction, string Wants, long Credits, long Reputation, int Count);

/// <summary>One refinery's contract offer row for the player: its value changes whenever the refinery gives a contract.</summary>
public sealed record ContractOffer(string Key, long Value, string? Where);

public sealed record NewStructure(int Id, string Name, string Type, string Kind, string? Blueprint);

/// <summary>Compact game state of one player, taken from one bridge poll.</summary>
/// <summary>A new warning about hostile turrets (the bridge lists each for half a minute, keyed once).</summary>
/// <param name="Drones">Above 0: this many hostile drones near the player instead of turrets (only faction and distance then).</param>
public sealed record ThreatInfo(string Key, string Name, string Faction, bool Vessel, int Distance, int Range, int EtaS, int Others, int Drones = 0);

/// <summary>A discovered POI on the player's playfield that matters for the pursued mission.</summary>
/// <param name="Key">Mission and POI: announced once.</param>
/// <param name="Sells">Internal names of mission items its traders sell (empty for the hand-in point).</param>
/// <param name="Locked">Why its traders don't trade with the player yet, or null.</param>
public sealed record Sighting(string Key, string Poi, string? Faction, bool HandIn, IReadOnlyList<string> Sells, string? Locked);

public sealed record GameState
{
    /// <summary>Places for the pursued mission on this playfield (null = not known this poll).</summary>
    public IReadOnlyList<Sighting>? Sightings { get; init; }
    /// <summary>The playfield the sightings are for: it can lag behind <see cref="Playfield"/> right after arriving.</summary>
    public string? SightingsPlayfield { get; init; }

    /// <summary>Turret warnings of the last half minute.</summary>
    public IReadOnlyList<ThreatInfo> Threats { get; init; } = [];

    public string? Player { get; init; }
    public string? Playfield { get; init; }
    public string? PlayfieldType { get; init; }
    public string? System { get; init; }
    public bool? Pvp { get; init; }

    public double? Health { get; init; }
    public double? HealthMax { get; init; }
    public double? Oxygen { get; init; }
    public double? OxygenMax { get; init; }
    public double? Food { get; init; }
    public double? FoodMax { get; init; }
    public double? Radiation { get; init; }
    public double? RadiationMax { get; init; }

    /// <summary>The own ship/base the player is in or at (see <see cref="Standing"/>).</summary>
    public string? ShipName { get; init; }
    /// <summary>
    /// Only at the structure: on its hull or next to it, inside its bounding box (the bridge's "standing"), not inside
    /// it (the game reports that). Not "in the ship": no boarding/leaving events, no tank events.
    /// </summary>
    public bool Standing { get; init; }
    public string? ShipType { get; init; }
    public bool IsPilot { get; init; }
    public double? ShipFuel { get; init; }
    public double? ShipFuelMax { get; init; }
    public double? ShipOxygen { get; init; }
    public double? ShipOxygenMax { get; init; }
    public double? ShipPentaxid { get; init; }
    public double? ShipPentaxidMax { get; init; }
    public bool? ShieldActive { get; init; }
    public bool? Powered { get; init; }
    /// <summary>The structure the ship is docked to (only while the player is on the ship), or null.</summary>
    public string? DockedTo { get; init; }
    /// <summary>Any landing gear extended (only while the player is on the ship); null = unknown or no landing gear.</summary>
    public bool? Landed { get; init; }
    /// <summary>Own (or faction) ships and bases created in the last minute (the bridge keeps each for 60 s).</summary>
    public IReadOnlyList<NewStructure> NewStructures { get; init; } = [];

    /// <summary>
    /// The own structure the item features work from when the player isn't on it (on foot, or set to another one):
    /// name, type, why ("last aboard", "nearest", "pinned"), distance. Null when the player is aboard the active one.
    /// </summary>
    public string? ActiveName { get; init; }
    public string? ActiveType { get; init; }
    public string? ActiveHow { get; init; }
    public double? ActiveDistance { get; init; }
    /// <summary>Why a set active structure was dropped (out of range, gone, other playfield).</summary>
    public string? ActiveNote { get; init; }

    /// <summary>A structure the player is inside that isn't theirs (POI, trader station, someone else's ship).</summary>
    public string? VisitingName { get; init; }
    public string? VisitingType { get; init; }
    public string? VisitingOwner { get; init; }

    /// <summary>The trader mission the player pursues (one line, from the bridge), its status (open, locked, done, gone).</summary>
    public string? PursuingLine { get; init; }
    public string? PursuingStatus { get; init; }
    /// <summary>The pursued mission's items with how many the player carries (personal inventory: bag + toolbar).</summary>
    public IReadOnlyList<(MissionNeed Need, int Have)>? PursuingProgress { get; init; }
    /// <summary>Everything the pursued (open) mission wants is in the personal inventory.</summary>
    public bool PursuingReady => PursuingStatus is "open" or "locked" && PursuingProgress is { Count: > 0 } pr && pr.All(x => x.Have >= x.Need.Count);
    /// <summary>The player's open trader missions (null = not known this poll, e.g. an older bridge).</summary>
    public IReadOnlyList<OpenMission>? OpenMissions { get; init; }

    /// <summary>Mining contract tokens in the player's inventory (bag + toolbar); null = no inventory data this poll.</summary>
    public IReadOnlyList<HeldContract>? HeldContracts { get; init; }
    /// <summary>The player's refinery contract offers (null = not known this poll).</summary>
    public IReadOnlyList<ContractOffer>? ContractOffers { get; init; }
    public long? Credits { get; init; }
    /// <summary>Delivery jobs of the POIs on the player's playfield (null = not known this poll).</summary>
    public IReadOnlyList<SiteJob>? SiteJobs { get; init; }
    /// <summary>What the ship picks up in this sector (null = not known this poll).</summary>
    public SectorInfo? Sector { get; init; }
    /// <summary>Scripted fights the player is in or just finished (null = not known this poll).</summary>
    public IReadOnlyList<FightInfo>? Fights { get; init; }
    /// <summary>Blocks the player destroyed, by block name, cumulative on their playfield server (null = none reported).</summary>
    public IReadOnlyDictionary<string, int>? DestroyedBlocks { get; init; }


    public bool InShip => ShipName != null && !Standing;

    public static double? Percent(double? value, double? max) =>
        value is { } v && max is > 0 ? Math.Clamp(v / max.Value * 100, 0, 100) : null;

    /// <summary>The lines kept in the character's context while the chat runs.</summary>
    public string ToContext()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[ EMPYRION: live game state of {Player} ]");
        var where = $"Location: {Playfield}";
        if (PlayfieldType != null) where += $" ({PlayfieldType})";
        if (System != null) where += $", system {System}";
        if (Pvp == true) where += ", PvP zone";
        sb.AppendLine(where);

        var vitals = new List<string>();
        if (Percent(Health, HealthMax) is { } h) vitals.Add($"health {h:0}%");
        if (Percent(Oxygen, OxygenMax) is { } o) vitals.Add($"suit oxygen {o:0}%");
        if (Percent(Food, FoodMax) is { } f) vitals.Add($"food {f:0}%");
        if (vitals.Count > 0) sb.AppendLine("Player: " + string.Join(", ", vitals));

        string Status()
        {
            var st = "";
            if (Powered == false) st += ", power off";
            if (ShieldActive == true) st += ", shield up";
            var tanks = new List<string>();
            if (Tank("fuel", ShipFuel, ShipFuelMax) is { } t1) tanks.Add(t1);
            if (Tank("O2", ShipOxygen, ShipOxygenMax) is { } t2) tanks.Add(t2);
            if (Tank("pentaxid", ShipPentaxid, ShipPentaxidMax) is { } t3) tanks.Add(t3);
            if (tanks.Count > 0) st += "; tanks: " + string.Join(", ", tanks);
            return st;
        }
        if (Standing && ShipName != null)
        {
            sb.AppendLine($"On foot at the {ShipType} '{ShipName}' (outside, on its hull or next to it){(ActiveName == null ? Status() : "")}");
        }
        else if (InShip)
        {
            // power/shield/tanks belong to the active structure: here only when the player is aboard that one
            sb.AppendLine($"{(IsPilot ? "Piloting" : "Aboard")} {ShipType} '{ShipName}'{(ActiveName == null ? Status() : "")}");
        }
        else if (VisitingName != null)
        {
            var what = VisitingType == "BA" ? "base" : VisitingType ?? "structure";
            sb.AppendLine($"On foot inside the {what} '{VisitingName}'{(VisitingOwner != null ? $" ({VisitingOwner})" : "")}, not the player's.");
        }
        else
        {
            sb.AppendLine("On foot.");
        }
        if (ActiveName != null)
        {
            var why = ActiveHow switch { "pinned" => "set by the player", "last aboard" => "last aboard", "nearest" => "nearest own", _ => ActiveHow };
            var away = ActiveDistance is { } d ? $", {(d < 1000 ? $"{Math.Max(10, Math.Round(d / 10) * 10):0} m" : $"{d / 1000:0.#} km")} away" : "";
            sb.AppendLine($"Active structure (containers, transfers, crafting): {ActiveType} '{ActiveName}' ({why}{away}){Status()}");
        }
        if (ActiveNote != null) sb.AppendLine($"Note: {ActiveNote}.");

        if (PursuingLine != null)
        {
            var progress = PursuingReady ? " (all of it is in the player's inventory: ready to hand in)"
                : PursuingProgress is { Count: > 0 } pr && PursuingStatus is "open" or "locked"
                    ? " (in the player's inventory: " + string.Join(", ", pr.Select(x => $"{Math.Min(x.Have, x.Need.Count)}/{x.Need.Count} {x.Need.Name}")) + ")"
                    : "";
            sb.AppendLine(PursuingStatus is "done" or "gone" ? $"Pursued mission: {PursuingLine}." : $"Pursuing: {PursuingLine}{progress}.");
        }

        foreach (var job in SiteJobs?.Where(j => !j.Done).Take(2) ?? [])
            sb.AppendLine($"Job here: {job.Where} wants {job.NeedsText} in its '{job.Container}' container for {job.RewardText}" +
                          $"{(job.Rep != null ? $" (needs {job.Rep} standing)" : "")}; one time per player.");
        // once the player talked to them, their request is a job (mission key "<poi id>-<playfield>#n"): no second line
        foreach (var call in Sector?.Calls.Where(c => !c.Done && OpenMissions?.Any(m => m.Kind == "job" && m.Key.StartsWith(c.Key + "-", StringComparison.Ordinal)) != true).Take(2) ?? [])
            sb.AppendLine($"Call for help here: {call.Where}{(call.Specific ? $" ({Short(call.Plea, 160)})" : "")}.");
        foreach (var fight in Fights?.Where(x => x.State == "active") ?? [])
        {
            var d = fight.Destroyed ?? 0;
            var cleared = fight.Cleared(d);
            sb.AppendLine(cleared >= fight.Waves.Count
                ? $"Combat: all {fight.Total} targets down{(fight.After != null ? $"; next: {fight.After}" : "")}."
                : $"Combat: wave {cleared + 1} of {fight.Waves.Count}, {d} of {fight.Total} enemy cores destroyed.");
        }
        foreach (var t in Sector?.Timed?.Where(t => t.State == "active") ?? [])
            sb.AppendLine(t.LeftS is > 0
                ? $"Against the clock: {t.Npc}'s mission, {FormatDuration(t.LeftS.Value)} left, {t.Count} of {t.Total} done."
                : $"Time ran out on the {t.Npc}'s mission: {t.Count} of {t.Total} done; return to the {t.Npc}.");
        if (Sector?.Scan is { Done: false, Gated: null } scan)
            sb.AppendLine($"Exploration site, not scanned yet: the ship's scanning table resolves the anomalies with {scan.ProbeName}" +
                          $"{(scan.CountText is { } n ? $" ({n} needed)" : "")}.");

        sb.Append("Use the empyrion_* tools for details (cargo, inventory).");
        return sb.ToString();
    }

    private static string Short(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd() + " …";

    private static string? Tank(string label, double? value, double? max) =>
        Percent(value, max) is { } p ? $"{label} {p:0}%" : null;

    private static string FormatDuration(double seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours}h {t.Minutes}m")
            : t.TotalMinutes >= 1 ? $"{t.Minutes}m {t.Seconds}s" : $"{t.Seconds}s";
    }
}
