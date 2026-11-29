using Voxta.Modules.Empyrion.Bridge;
using Xunit;

public class ThreatEventTests
{
    static GameState State(params ThreatInfo[] threats) => new() { Player = "Player1", Playfield = "Akua Sector", Threats = threats };
    static ThreatInfo Carrier(string key = "1", int eta = 12, int others = 0) => new(key, "Malrak-Class Carrier", "Zirax", true, 1900, 1400, eta, others);

    [Fact]
    public void A_new_warning_is_one_urgent_spoken_event()
    {
        var e = Assert.Single(GameEvents.Diff(State(), State(Carrier())));
        Assert.True(e.Important && e.Urgent);
        Assert.Contains("hostile Zirax vessel 'Malrak-Class Carrier' in about 12 seconds", e.Description);
        Assert.Empty(GameEvents.Diff(State(Carrier()), State(Carrier())));
    }

    [Fact]
    public void Already_in_reach_and_neighbours_are_said()
    {
        var e = Assert.Single(GameEvents.Diff(State(), State(Carrier(eta: 0, others: 3))));
        Assert.StartsWith("The player is within reach", e.Description);
        Assert.Contains("3 more armed", e.Description);
    }

    [Fact]
    public void Urgent_events_ignore_the_cooldown()
    {
        var events = new List<GameEvent> { new("Other", "x", true), new("TurretWarning", "y", true) { Urgent = true } };
        Assert.Equal("TurretWarning", Assert.Single(GameEvents.ToSpeak(events, cooledDown: false)).Name);
        Assert.Equal(2, GameEvents.ToSpeak(events, cooledDown: true).Count);
    }

    [Fact]
    public void Drones_have_their_own_call_out()
    {
        var e = Assert.Single(GameEvents.Diff(State(), State(new ThreatInfo("7", "", "Zirax", false, 850, 0, 0, 0, Drones: 4))));
        Assert.Equal("drone_warning", e.Id);
        Assert.True(e.Important && e.Urgent);
        Assert.Contains("4 drones approaching!", e.Description);
    }
}
