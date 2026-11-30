using System.Text.Json;
using Voxta.Modules.Empyrion.Bridge;
using Voxta.Modules.Empyrion.Configuration;
using Xunit;

public class CombatEventTests
{
    const string Steam = "76561198000000001";

    static CombatInfo? Parse(string combatJson)
    {
        using var doc = JsonDocument.Parse($$"""{"combat": {"{{Steam}}": {{combatJson}} } }""");
        return GameView.ParseCombat(doc.RootElement, Steam);
    }

    static GameState State(CombatInfo? c = null) => new() { Player = "Player1", Playfield = "Akua", Combat = c };

    const string Live = """
        "live": {
          "sweep": [{"name": "Zirax Sentinel", "count": 3, "nearest": 12, "big": false}, {"name": "Mecha Bot Tank", "count": 1, "nearest": 40, "big": true}],
          "held": {"name": "Assault Rifle", "loaded": 12, "rounds": 72, "magazine": 30, "ammo": "5.8mm Bullet"},
          "poi": {"name": "Abandoned Bunker", "inside": true, "kills": 5, "timeS": 420, "deaths": 1, "shots": 300, "coreDown": false,
                  "byType": [{"name": "Horrific Nightmare", "count": 4, "big": false}, {"name": "Mecha Bot Tank", "count": 1, "big": true}]},
          "lastDeath": {"killer": "Mecha Bot Tank", "agoS": 12}
        }
        """;

    [Fact]
    public void Parse_LiveState_AndContextLines()
    {
        var c = Parse("{" + Live + """, "events": []}""");
        Assert.NotNull(c);
        Assert.Equal(2, c.Sweep.Count);
        Assert.True(c.Sweep[1].Big);
        Assert.Equal(72, c.Held!.Rounds);
        Assert.Equal("Mecha Bot Tank", c.LastKiller);
        var ctx = State(c).ToContext();
        Assert.Contains("Sensor sweep (hostiles alive within 150 m, through walls): 3 Zirax Sentinel at 12 m, 1 Mecha Bot Tank (BIG) at 40 m.", ctx);
        Assert.Contains("Holding: Assault Rifle, 12 loaded, 72 rounds in total (2.4 magazines of 30; 5.8mm Bullet).", ctx);
        Assert.Contains("POI 'Abandoned Bunker' (inside): 5 enemies killed (4 Horrific Nightmare), among them the big ones: 1 Mecha Bot Tank, 7 min there, 1 death, core still up.", ctx);
        Assert.Contains("Last death: killed by Mecha Bot Tank", ctx);
    }

    [Fact]
    public void NoCombatData_NoLines()
    {
        using (var doc = JsonDocument.Parse("""{"combat": {}}"""))
            Assert.Null(GameView.ParseCombat(doc.RootElement, Steam));
        var empty = Parse("""{"live": null}""");
        Assert.NotNull(empty);
        Assert.Empty(empty.Sweep);
        Assert.DoesNotContain("Sensor sweep", State(empty).ToContext());
        Assert.DoesNotContain("Sensor sweep", State().ToContext());
    }

    [Fact]
    public void BigEnemy_SpokenAtOnce_EachKeyOnce()
    {
        var withEvent = Parse("""{"live": {"sweep": []}, "events": [{"key": "9", "kind": "big_enemy", "nearest": 35, "enemies": [{"name": "Mecha Bot Tank", "count": 1}, {"name": "Assault Mech", "count": 2}]}]}""");
        var e = Assert.Single(GameEvents.Diff(State(Parse("""{"live": {}, "events": []}""")), State(withEvent)));
        Assert.Equal("BigEnemy", e.Name);
        Assert.True(e.Important);
        Assert.True(e.Urgent);
        Assert.StartsWith("Big enemy on the sensor sweep: 1 Mecha Bot Tank and 2 Assault Mech, the nearest 35 m away.", e.Description);
        Assert.Empty(GameEvents.Diff(State(withEvent), State(withEvent)));
    }

    [Fact]
    public void PoiEntered_WithStorySpoken_WithoutStoryOnlyANote()
    {
        var story = Parse("""{"events": [{"key": "1", "kind": "poi_entered", "poi": "Abandoned Bunker", "faction": "Alien", "terminal": "Log", "lore": "We sealed the doors.\nNobody came back."}]}""");
        var e = Assert.Single(GameEvents.Diff(State(), State(story)));
        Assert.True(e.Important);
        Assert.Contains("'Abandoned Bunker' (Alien) for the first time. Its info terminal ('Log') tells this story: \"We sealed the doors. / Nobody came back.\"", e.Description);
        Assert.Contains("short summary", e.Description);

        var bare = Parse("""{"events": [{"key": "2", "kind": "poi_entered", "poi": "Zirax Outpost", "faction": "Zirax"}]}""");
        var q = Assert.Single(GameEvents.Diff(State(), State(bare)));
        Assert.False(q.Important);
        Assert.Equal("The player entered the POI 'Zirax Outpost' (Zirax) for the first time.", q.Description);
    }

    [Fact]
    public void PoiCleared_Summary()
    {
        var c = Parse("""
            {"events": [{"key": "3", "kind": "poi_cleared", "poi": {"name": "Zirax Outpost", "inside": false, "kills": 103, "timeS": 1500, "deaths": 2, "shots": 640, "coreDown": true,
              "byType": [{"name": "Horrific Nightmare", "count": 50, "big": false}, {"name": "Zirax Sentinel", "count": 50, "big": false},
                         {"name": "Mecha Bot Tank", "count": 2, "big": true}, {"name": "Assault Mech", "count": 1, "big": true}]}}]}
            """);
        var e = Assert.Single(GameEvents.Diff(State(), State(c)));
        Assert.Equal("PoiCleared", e.Name);
        Assert.StartsWith("The core of the POI 'Zirax Outpost' is destroyed. Combat summary: 103 enemies killed (50 Horrific Nightmare and 50 Zirax Sentinel), " +
                          "among them the big ones: 2 Mecha Bot Tank and 1 Assault Mech, 25 min there, 2 deaths, about 640 shots fired.", e.Description);
    }

    [Fact]
    public void LowAmmo_EnergyWeapon_OneChargePerMagazine()
    {
        var c = Parse("""{"events": [{"key": "5", "kind": "low_ammo", "weapon": "Laser Minigun", "rounds": 400, "magazine": 250, "ammo": "Pulse Laser Charge", "perMagazine": true}]}""");
        var e = Assert.Single(GameEvents.Diff(State(), State(c)));
        Assert.Equal("Low ammo: the player's Laser Minigun has 400 rounds left (1.6 magazines); it takes Pulse Laser Charge. One of these refills a whole magazine, so a few are enough. " +
                     "Warn briefly and offer to move ammo from the active structure (empyrion_transfer_items) or to craft more (empyrion_craft).", e.Description);
    }

    [Fact]
    public void LowAmmo_OffersTransferOrCraft_ModeSilentDropsTheInstruction()
    {
        var c = Parse("""{"events": [{"key": "4", "kind": "low_ammo", "weapon": "Assault Rifle", "rounds": 55, "magazine": 30, "ammo": "5.8mm Bullet"}]}""");
        var e = Assert.Single(GameEvents.Diff(State(), State(c)));
        Assert.Equal("Low ammo: the player's Assault Rifle has 55 rounds left (1.8 magazines); it takes 5.8mm Bullet. Warn briefly and offer to move ammo from the active structure (empyrion_transfer_items) or to craft more (empyrion_craft).", e.Description);

        var silent = GameEventConfig.From(id => id == "low_ammo" ? GameEventSettings.Silent : null, null);
        var s = Assert.Single(GameEvents.Diff(State(), State(c), config: silent));
        Assert.False(s.Important);
        Assert.DoesNotContain("offer", s.Description);
    }

    [Fact]
    public void Death_NamesTheKiller_WhenKnown()
    {
        var c = Parse("{" + Live + """, "events": []}""");
        var prev = State() with { Health = 50, HealthMax = 100 };
        var next = State(c) with { Health = 0, HealthMax = 100 };
        var e = Assert.Single(GameEvents.Diff(prev, next), x => x.Id == "health_empty");
        Assert.Equal("Player1 died, killed by Mecha Bot Tank.", e.Description);
    }

    static CombatInfo Death(string? killer, long? ago) => new([], null, null, killer, ago, []);

    [Fact]
    public void Killer_ArrivingAfterTheDeathLine_IsANote_Once()
    {
        // poll 1: health 0, no killer known yet
        var alive = State() with { Health = 50, HealthMax = 100 };
        var dead = State(Death(null, null)) with { Health = 0, HealthMax = 100 };
        var first = GameEvents.Diff(alive, dead);
        Assert.Equal("Player1 died.", Assert.Single(first, e => e.Id == "health_empty").Description);
        // poll 2: the bridge names the killer
        var named = State(Death("Abomination", 3)) with { Health = 0, HealthMax = 100 };
        var note = Assert.Single(GameEvents.Diff(dead, named));
        Assert.Equal("Player1 was killed by Abomination.", note.Description);
        Assert.False(note.Important);
        // poll 3: same death, nothing new
        var later = State(Death("Abomination", 5)) with { Health = 100, HealthMax = 100 };
        Assert.DoesNotContain(GameEvents.Diff(named, later), e => e.Name == "DeathCause");
        // a death line that already names the killer gets no extra note
        var both = GameEvents.Diff(alive, named);
        Assert.Single(both, e => e.Id == "health_empty");
        Assert.DoesNotContain(both, e => e.Name == "DeathCause");
    }

    static PoiStats Run(int kills) => new("Abandoned Reactor", true, 20, kills, [new("Abomination", 50, false), new("Mecha Bot Tank", 1, true)], 900, 1, 0, false);

    [Theory]
    [InlineData(48, 50, 60, true)]    // passes 50, quiet 60 s
    [InlineData(48, 50, 59, false)]   // talked recently: skipped
    [InlineData(70, 76, 120, true)]   // passes 75, quiet 120 s
    [InlineData(70, 76, 119, false)]
    [InlineData(51, 74, 600, false)]  // no milestone passed
    [InlineData(99, 101, 60, true)]   // passes 100
    [InlineData(50, 50, 600, false)]  // no new kills
    [InlineData(10, 20, 600, false)]
    public void KillReport_AtMilestones(int before, int total, int silenceS, bool due)
    {
        var e = GameEvents.KillReport(Run(total), before, TimeSpan.FromSeconds(silenceS));
        Assert.Equal(due, e != null);
        if (e == null) return;
        Assert.True(e.Important);
        Assert.StartsWith($"Status report from the POI 'Abandoned Reactor': {total} enemies killed (50 Abomination), among them the big ones: 1 Mecha Bot Tank so far, 15 min there, 1 death, the core is still up.", e.Description);
    }

    [Fact]
    public void KillReport_Off()
    {
        var off = GameEventConfig.From(id => id == "kill_report" ? GameEventSettings.Off : null, null);
        Assert.Null(GameEvents.KillReport(Run(100), 99, TimeSpan.FromMinutes(5), off));
    }

    [Fact]
    public void Afflictions_ContextLine()
    {
        var c = Parse("""
            {"live": {"sweep": [], "healing": true, "conditions": [
              {"id": "DermalBurn", "name": "Dermal Burn", "leftS": 48, "elapsedS": 132, "worsens": "Infected Wound", "cure": "Antibiotic Ointment", "cureItem": "AntibioticOintment", "carried": null},
              {"id": "OpenWound", "name": "Open Wound", "leftS": 300, "elapsedS": 10, "worsens": null, "cure": "Bandages", "cureItem": "Bandages", "carried": "Bandages"}]}, "events": []}
            """);
        Assert.NotNull(c);
        Assert.True(c.Healing);
        Assert.Equal(2, c.Conditions!.Count);
        Assert.Contains("Afflictions: Dermal Burn (48 s left, then it turns into Infected Wound; cured by Antibiotic Ointment, none in the inventory); " +
                        "Open Wound (5 min left; the player carries Bandages, which cures it). A med item is healing the player right now.", State(c).ToContext());
    }

    [Fact]
    public void Untreated_FactsOnly_CureNotCarried()
    {
        var c = Parse("""{"events": [{"key": "8", "kind": "affliction_untreated", "name": "Infected Wound", "leftS": 450, "worsens": "Sepsis", "cure": "Trauma Kit", "cureItem": "Medikit01", "eases": "Antibiotic Ointment"}]}""");
        var e = Assert.Single(GameEvents.Diff(State(), State(c)));
        Assert.Equal("AfflictionUntreated", e.Name);
        Assert.True(e.Important);
        Assert.Equal("The player has had Infected Wound for over a minute; 7 min left, then it turns into Sepsis. Nothing in their inventory cures it; " +
                     "Trauma Kit does. They carry Antibiotic Ointment, which only eases it. Tell the player briefly.", e.Description);
    }

    [Fact]
    public void Untreated_NoTimer()
    {
        var c = Parse("""{"events": [{"key": "10", "kind": "affliction_untreated", "name": "Radiation Burn", "leftS": null, "untimed": true, "cure": "Anti-Radiation Infusion", "cureItem": "RadiationImmunityShot"}]}""");
        var e = Assert.Single(GameEvents.Diff(State(), State(c)));
        Assert.Equal("The player has had Radiation Burn for over a minute; no timer, it stays until cured or its cause is gone. " +
                     "Nothing in their inventory cures it; Anti-Radiation Infusion does. Tell the player briefly.", e.Description);
    }

    [Fact]
    public void Untreated_CureInTheShip()
    {
        var c = Parse("""{"events": [{"key": "11", "kind": "affliction_untreated", "name": "Poison", "leftS": 500, "cure": "Anti-Toxic Pills", "cureItem": "AntiToxicPills", "aboardChecked": true, "aboard": "Anti-Toxic Pills", "aboardCount": 6, "aboardWhere": "Medical Locker"}]}""");
        var e = Assert.Single(GameEvents.Diff(State(), State(c)));
        Assert.Equal("The player has had Poison for over a minute; 8 min left. Nothing in their inventory cures it. The containers in reach have 6 Anti-Toxic Pills " +
                     "(most in 'Medical Locker'). Tell the player briefly.", e.Description);
    }

    [Fact]
    public void Untreated_NotInTheShipEither()
    {
        var c = Parse("""{"events": [{"key": "12", "kind": "affliction_untreated", "name": "Poison", "leftS": 500, "cure": "Anti-Toxic Pills", "cureItem": "AntiToxicPills", "aboardChecked": true}]}""");
        var e = Assert.Single(GameEvents.Diff(State(), State(c)));
        Assert.Equal("The player has had Poison for over a minute; 8 min left. Nothing in their inventory or in the containers in reach cures it; Anti-Toxic Pills does. " +
                     "Tell the player briefly.", e.Description);
    }

    [Fact]
    public void Untreated_FactsOnly_CureCarried()
    {
        var c = Parse("""{"events": [{"key": "9", "kind": "affliction_untreated", "name": "Open Wound", "leftS": 200, "cure": "Bandages", "cureItem": "Bandages", "carried": "Bandages"}]}""");
        var e = Assert.Single(GameEvents.Diff(State(), State(c)));
        Assert.Equal("The player has had Open Wound for over a minute; 3 min left. They carry Bandages, which cures it. " +
                     "Tell the player briefly.", e.Description);
    }

    [Fact]
    public void AutoHeal_ToldAfterwards()
    {
        var c = Parse("""{"events": [{"key": "10", "kind": "auto_heal", "item": "Health Pack", "percent": 42, "heals": 252, "cured": ["Open Wound"]}]}""");
        var e = Assert.Single(GameEvents.Diff(State(), State(c)));
        Assert.Equal("AutoHeal", e.Name);
        Assert.Equal("You just used Health Pack from the player's inventory for them through the suit (auto-heal): their health was at 42%; " +
                     "it heals about 252 and cured Open Wound. Tell the player in one short sentence.", e.Description);
    }

    [Fact]
    public void AutoHealNone_OffersToBringOne()
    {
        var c = Parse("""{"events": [{"key": "11", "kind": "auto_heal_none", "percent": 38, "items": ["Bandages", "Health Pack"], "rare": ["Emergency Life Support"]}]}""");
        var e = Assert.Single(GameEvents.Diff(State(), State(c)));
        Assert.StartsWith("The player's health is at 38% and auto-heal found no healing item in their inventory (only Emergency Life Support, rare, " +
                          "used only if the player asks for it). Healing items: Bandages, Health Pack. Warn the player briefly and offer", e.Description);
        Assert.Contains("empyrion_use_item", e.Description);
    }

    [Fact]
    public void MedsCarried_InTheContext()
    {
        var c = Parse("""{"live": {"sweep": [], "meds": [{"name": "Bandages", "count": 3, "heals": 101, "rare": false}, {"name": "Emergency Life Support", "count": 1, "heals": 500, "rare": true}], "autoHealAt": 50}}""");
        var ctx = State(c).ToContext();
        Assert.Contains("Med items in the player's inventory (usable with empyrion_use_item): 3 Bandages (heals ~101), " +
                        "1 Emergency Life Support (heals ~500) (rare: only if the player asks for it). Auto-heal is on: at 50% health a healing item is used by itself.", ctx);
    }

    [Fact]
    public void UseItemResult_Text()
    {
        using var ok = System.Text.Json.JsonDocument.Parse("""{"ok": true, "used": "Bandages", "cured": ["Open Wound"], "effect": "Medikit Bandages", "heals": 101, "healthBefore": 230, "healthMax": 500}""");
        Assert.Equal("Used Bandages from the player's inventory. Cured: Open Wound. Effect started: Medikit Bandages. Heals about 101 (health was 230 of 500).",
            GameView.UseItemResult(ok.RootElement));
        using var none = System.Text.Json.JsonDocument.Parse("""{"ok": false, "error": "No Bandages in the player's inventory.", "hint": "Move one there first."}""");
        Assert.Equal("No Bandages in the player's inventory. Move one there first.", GameView.UseItemResult(none.RootElement));
    }

    [Fact]
    public void HealthWarnings_WaitWhileHealing_DeathDoesnt()
    {
        var healing = new CombatInfo([], null, null, null, null, [], [], Healing: true);
        var prev = State(healing) with { Health = 30, HealthMax = 100 };
        Assert.DoesNotContain(GameEvents.Diff(prev, State(healing) with { Health = 20, HealthMax = 100 }), e => e.Id == "health_warning");
        Assert.DoesNotContain(GameEvents.Diff(prev, State(healing) with { Health = 10, HealthMax = 100 }), e => e.Id == "health_low");
        Assert.Contains(GameEvents.Diff(prev, State(healing) with { Health = 0, HealthMax = 100 }), e => e.Id == "health_empty");
        Assert.Contains(GameEvents.Diff(prev with { Combat = null }, State() with { Health = 20, HealthMax = 100 }), e => e.Id == "health_warning");
    }

    [Fact]
    public void CombatEvents_WaitForTheCooldown_OthersDont()
    {
        var held = new List<(GameEvent Event, DateTimeOffset Since)>();
        var t0 = DateTimeOffset.UtcNow;
        var lore = new GameEvent("PoiEntered", "story", true, Id: "poi_entered");
        var seat = new GameEvent("LeftPilotSeat", "seat", true, Id: "left_pilot_seat");
        var turret = new GameEvent("TurretWarning", "turret", true, Id: "turret_warning") { Urgent = true };

        // a turret warning was just spoken: the story waits, other events pass
        var now = GameEvents.HoldForCooldown([lore, seat], held, cooledDown: false, t0);
        Assert.Equal([seat], now);
        Assert.Single(held);
        // still cooling down: nothing new
        Assert.Empty(GameEvents.HoldForCooldown([], held, false, t0.AddSeconds(10)));
        // cooled down: the story comes, spoken
        var later = GameEvents.HoldForCooldown([turret], held, true, t0.AddSeconds(31));
        Assert.Equal(["PoiEntered", "TurretWarning"], later.Select(e => e.Name));
        Assert.True(later[0].Important);
        Assert.Empty(held);
    }

    [Fact]
    public void HeldTooLong_BecomesANote()
    {
        var held = new List<(GameEvent Event, DateTimeOffset Since)>();
        var t0 = DateTimeOffset.UtcNow;
        GameEvents.HoldForCooldown([new GameEvent("PoiCleared", "summary", true, Id: "poi_cleared")], held, false, t0);
        var e = Assert.Single(GameEvents.HoldForCooldown([], held, false, t0.AddSeconds(91)));
        Assert.False(e.Important);
        Assert.Empty(held);
    }

    [Fact]
    public void BossFight_StartAndHalf_BossLine()
    {
        var c = Parse("""{"live": {"sweep": [], "bosses": [{"name": "Mechatank Boss", "percent": 62}]}, "events": [{"key": "20", "kind": "boss_fight", "stage": "started", "boss": "Mechatank Boss", "percent": 97, "poi": "Abandoned Factory"}]}""");
        Assert.Contains("Boss: Mechatank Boss at 62% HP.", State(c).ToContext());
        var e = Assert.Single(GameEvents.Diff(State(), State(c)));
        Assert.Equal("BossFight", e.Name);
        Assert.StartsWith("The boss fight has started: the Mechatank Boss is taking damage (97% left).", e.Description);
        Assert.True(e.Urgent);                                     // not held behind the reaction cooldown
        Assert.Single(GameEvents.ToSpeak([e], cooledDown: false));
        var half = Parse("""{"events": [{"key": "21", "kind": "boss_fight", "stage": "half", "boss": "Mechatank Boss", "percent": 49}]}""");
        Assert.StartsWith("The Mechatank Boss is down to half its hit points (49% left).", Assert.Single(GameEvents.Diff(State(), State(half))).Description);
    }
}
