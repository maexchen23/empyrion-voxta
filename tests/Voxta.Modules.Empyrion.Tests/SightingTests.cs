using Voxta.Modules.Empyrion.Bridge;
using Xunit;

public class SightingTests
{
    static readonly DateTimeOffset T0 = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
    static readonly Dictionary<string, int> NoneInReach = new() { ["ReactorCore"] = 0 };

    static Sighting Seller(string key = "m#1|1", string? locked = null) => new(key, "Fusion Powerplant", "Polaris", false, ["ReactorCore"], locked);
    static Sighting HandIn() => new("m#1|9", "Test Factory", "Polaris", true, [], null);

    static GameState State(string playfield = "Akua", string? data = null, params Sighting[] sightings) => new()
    {
        Player = "Player1", Playfield = playfield, Sightings = sightings, SightingsPlayfield = data ?? playfield, PursuingStatus = "open",
        PursuingProgress = [(new MissionNeed("ReactorCore", "Reactor Core", 5), 0)], OpenMissions = [new OpenMission("m#1", "factory", "line")],
    };

    static GameEvent Arrival() => new("PlayfieldChanged", "Arrived at Akua.", true, Id: "playfield_changed");

    static List<GameEvent> Run(SightingAnnouncer a, GameState prev, GameState next, int seconds = 0, List<GameEvent>? events = null,
        Dictionary<string, int>? reach = null) => a.Process(prev, next, events ?? [], false, reach ?? NoneInReach, T0.AddSeconds(seconds));

    [Fact]
    public void A_newly_discovered_seller_is_its_own_call_out_once()
    {
        var a = new SightingAnnouncer();
        var e = Assert.Single(Run(a, State(), State(sightings: Seller())));
        Assert.Equal("WantedSighting", e.Name);
        Assert.True(e.Important && e.Urgent);
        Assert.Contains("'Fusion Powerplant' (Polaris), which sells Reactor Core", e.Description);
        Assert.Empty(Run(a, State(sightings: Seller()), State(sightings: Seller()), 2));
    }

    [Fact]
    public void What_is_known_on_arrival_is_part_of_the_arrival_comment()
    {
        var e = Assert.Single(Run(new SightingAnnouncer(), State("Space"), State(sightings: [Seller(), HandIn()]), events: [Arrival()]));
        Assert.Equal("PlayfieldChanged", e.Name);
        Assert.StartsWith("Arrived at Akua. For the pursued mission", e.Description);
        Assert.Contains("handed in", e.Description);
        Assert.Contains("in one go", e.Description);
    }

    [Fact]
    public void An_arrival_waits_for_the_data_of_the_new_playfield()
    {
        var a = new SightingAnnouncer();
        var stale = State(data: "Space");
        Assert.Empty(Run(a, State("Space"), stale, 0, [Arrival()]));
        var e = Assert.Single(Run(a, stale, State(sightings: Seller()), 2));
        Assert.Equal("PlayfieldChanged", e.Name);
        Assert.Contains("Fusion Powerplant", e.Description);
    }

    [Fact]
    public void An_arrival_goes_out_alone_when_the_data_does_not_come()
    {
        var a = new SightingAnnouncer();
        var stale = State(data: "Space");
        Assert.Empty(Run(a, State("Space"), stale, 0, [Arrival()]));
        Assert.Empty(Run(a, stale, stale, 6));
        Assert.Equal("Arrived at Akua.", Assert.Single(Run(a, stale, stale, 8)).Description);
    }

    [Fact]
    public void Enough_in_the_ship_or_an_unknown_amount_means_no_mention_of_sellers()
    {
        var a = new SightingAnnouncer();
        Assert.Equal("ReactorCore", Assert.Single(a.ToCount(State(sightings: Seller()))).Item);
        Assert.Empty(Run(a, State(), State(sightings: Seller()), reach: new() { ["ReactorCore"] = 5 }));
        Assert.Empty(Run(a, State(), State(sightings: Seller()), 2, reach: []));
        // used up later: still news
        Assert.Single(Run(a, State(), State(sightings: Seller()), 4));
    }

    [Fact]
    public void The_hand_in_point_is_only_news_on_arrival()
    {
        Assert.Empty(Run(new SightingAnnouncer(), State(), State(sightings: HandIn())));
    }

    [Fact]
    public void Nothing_where_the_mission_was_just_picked_up_until_the_player_comes_back()
    {
        var a = new SightingAnnouncer();
        var before = State() with { OpenMissions = [] };
        Assert.Empty(Run(a, before, State(sightings: [Seller(), HandIn()])));
        Assert.Empty(Run(a, State(), State(sightings: [Seller(), HandIn()]), 60));
        Run(a, State(), State("Space"), 100);
        var e = Assert.Single(Run(a, State("Space"), State(sightings: [Seller(), HandIn()]), 200, [Arrival()]));
        Assert.Contains("handed in", e.Description);
        Assert.Contains("Fusion Powerplant", e.Description);
    }

    [Fact]
    public void The_first_poll_only_remembers()
    {
        var a = new SightingAnnouncer();
        Assert.Empty(a.Process(null, State(sightings: Seller()), [], true, NoneInReach, T0));
        Assert.Empty(Run(a, State(), State(sightings: Seller()), 2));
    }
}
