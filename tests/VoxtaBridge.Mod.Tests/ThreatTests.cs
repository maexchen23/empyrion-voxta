using VoxtaBridge;
using Xunit;

public class TurretRangesTests
{
    static TurretRanges Load()
    {
        var r = new TurretRanges();
        r.LoadBlocks(new StringReader("""
            { Block Id: 1, Name: TurretGun   # comment
              WeaponItem: GunWeapon
            }
            { Block Id: 2, Name: TurretGunRetract, Ref: TurretGun
            }
            { Block Name: TurretDrill
              WeaponItem: GunWeapon
            }
            { Block Name: SentryGun01
              WeaponItem: GunWeapon
            }
            { Block Name: TurretBlocks
            }
            { Block Name: BrokenTurretDome
            }
            { Block Name: BrokenTurretGun, Ref: BrokenTurretDome
            }
            """));
        r.LoadItems(new StringReader("""
            { +Item Id: 900, Name: BaseWeapon
              { Child 0
                Range: 650, display: false
                RangeSpace: 1500, display: false
              }
              { Child 1
                Range: 10
              }
            }
            { +Item Id: 901, Name: GunWeapon, Ref: BaseWeapon
              { Child 0
                Range: 700, display: false
              }
            }
            """));
        return r;
    }

    [Fact]
    public void Range_follows_the_weapon_item_and_its_refs()
    {
        var r = Load();
        Assert.Equal(700, r.Of("TurretGunRetract", space: false));
        Assert.Equal(1500, r.Of("TurretGun", space: true));
    }

    [Fact]
    public void Header_names_with_trailing_characters_resolve() => Assert.Equal(700, Load().Of("TurretGunRetract4", false));

    [Fact]
    public void Sentry_guns_drills_and_unknown_blocks_do_not_count()
    {
        var r = Load();
        Assert.Null(r.Longest(["SentryGun015", "TurretDrill", "TurretBlocks", "Turret", "TurretUnknown"], false));
        Assert.Equal(700, r.Longest(["SentryGun015", "TurretGun"], false));
    }

    [Fact]
    public void Broken_decoration_has_no_range_but_a_text_cut_of_its_name_would()
    {
        var r = Load();
        Assert.Null(r.Of("BrokenTurretGun", false));        // exact name from the block table
        Assert.Equal(700, r.Of("TurretGunE", false));       // what a text match used to make of it
    }

    [Fact]
    public void A_later_file_replaces_a_range()
    {
        var r = Load();
        r.LoadItems(new StringReader("{ Item Name: GunWeapon\n { Child 0\n Range: 800\n }\n}"));
        Assert.Equal(800, r.Of("TurretGun", false));
    }
}

public class ThreatRulesTests
{
    static Threat Base(double x = 0, double y = 0, long id = 1, double range = 800) =>
        new() { Id = id, Name = "Test Base", Faction = "Zirax", X = x, Y = y, Range = range };

    /// <summary>A track flying along x at the given speed and height, one sample every 2 s, ending at <paramref name="endX"/>.</summary>
    static Track Fly(double endX, double speed, double height = 0, int seconds = 24)
    {
        var t = new Track();
        for (var s = 0; s <= seconds; s += 2) t.Add(1000 + s, endX - speed * (seconds - s), height, 0);
        return t;
    }

    [Fact]
    public void Warns_when_the_course_reaches_the_margin_within_30_seconds()
    {
        // margin radius 1000 m; 3900 m away at 100 m/s: 29 s
        var w = Assert.Single(new ThreatRules().Check(Fly(-3900, 100), [Base()], planet: true));
        Assert.Equal(29, w.EtaSeconds, 1);
    }

    [Fact]
    public void Quiet_when_too_far_flying_away_or_passing_by()
    {
        Assert.Empty(new ThreatRules().Check(Fly(-4100, 100), [Base()], true));
        Assert.Empty(new ThreatRules().Check(Fly(-2000, -100), [Base()], true));
        Assert.Empty(new ThreatRules().Check(Fly(-2000, 100), [Base(y: 1200)], true));
    }

    [Fact]
    public void A_closing_vessel_counts_for_a_parked_player()
    {
        var carrier = Base(x: 2000);
        carrier.Vx = -50;
        Assert.Equal(20, Assert.Single(new ThreatRules().Check(Fly(0, 0), [carrier], true)).EtaSeconds, 1);
    }

    [Fact]
    public void Level_flight_high_above_is_exploring_but_only_on_planets()
    {
        // range 800: suppressed from 800 m up; the planet margin radius is 1000 m
        Assert.Empty(new ThreatRules().Check(Fly(-800, 100, height: 950), [Base()], planet: true));
        Assert.Single(new ThreatRules().Check(Fly(-800, 100, height: 950), [Base()], planet: false));
        Assert.Single(new ThreatRules().Check(Fly(-800, 100, height: 600), [Base()], planet: true));
        Assert.Empty(new ThreatRules().Check(Fly(-500, 100, height: 810), [Base()], planet: true));
        Assert.Single(new ThreatRules().Check(Fly(-500, 100, height: 790), [Base()], planet: true));
        // not level for long enough yet
        Assert.Single(new ThreatRules().Check(Fly(-800, 100, height: 950, seconds: 10), [Base()], planet: true));
    }

    [Fact]
    public void Space_warns_at_twice_the_range()
    {
        Assert.Equal(0, Assert.Single(new ThreatRules().Check(Fly(-1590, 0), [Base()], planet: false)).EtaSeconds);
        Assert.Empty(new ThreatRules().Check(Fly(-1610, 0), [Base()], planet: false));
        Assert.Empty(new ThreatRules().Check(Fly(-1590, 0), [Base()], planet: true));
    }

    [Fact]
    public void Once_per_target_until_the_player_has_left()
    {
        var rules = new ThreatRules();
        Assert.Single(rules.Check(Fly(-900, 0), [Base()], true));
        Assert.Empty(rules.Check(Fly(-900, 0), [Base()], true));
        Assert.Empty(rules.Check(Fly(-1400, 0), [Base()], true)); // within 1.5 × the margin radius
        Assert.Empty(rules.Check(Fly(-1600, 0), [Base()], true));
        Assert.Single(rules.Check(Fly(-900, 0), [Base()], true));
    }

    [Fact]
    public void A_warning_from_beyond_the_rearm_distance_does_not_repeat_on_the_way_in()
    {
        // margin radius 1000 m, re-arm distance 1500 m; at 100 m/s the warning comes from up to 4000 m
        var rules = new ThreatRules();
        Assert.Single(rules.Check(Fly(-3900, 100), [Base()], true));
        Assert.Empty(rules.Check(Fly(-3700, 100), [Base()], true));
        Assert.Empty(rules.Check(Fly(-1600, 100), [Base()], true));
        // turned away, but not much farther out than where the warning came: still the same approach
        Assert.Empty(rules.Check(Fly(-4100, -100), [Base()], true));
        Assert.Empty(rules.Check(Fly(-3700, 100), [Base()], true));
        // clearly left
        Assert.Empty(rules.Check(Fly(-4500, -100), [Base()], true));
        Assert.Single(rules.Check(Fly(-3700, 100), [Base()], true));
    }

    [Fact]
    public void Neighbouring_structures_share_one_warning()
    {
        var rules = new ThreatRules();
        var cluster = new[] { Base(), Base(x: 300, id: 2), Base(x: 500, id: 3) };
        var w = Assert.Single(rules.Check(Fly(-900, 0), cluster, true));
        Assert.Equal(1, w.Lead.Id);
        Assert.Equal(2, w.Others);
        Assert.Empty(rules.Check(Fly(-200, 0), cluster, true));
    }

    [Fact]
    public void A_spread_out_base_is_one_group_but_vessels_are_not_part_of_it()
    {
        var rules = new ThreatRules();
        var chain = new[] { Base(), Base(x: 1400, id: 2), Base(x: 2800, id: 3) };
        Assert.Equal(2, Assert.Single(rules.Check(Fly(-900, 0), chain, true)).Others);
        // on to the far end of the base: still the same group
        Assert.Empty(rules.Check(Fly(3600, 0), chain, true));
        var ship = Base(x: 3600, id: 4);
        ship.Vessel = true;
        Assert.Equal(4, Assert.Single(rules.Check(Fly(3600, 0), [.. chain, ship], true)).Lead.Id);
        // gone from all of it, then back
        Assert.Empty(rules.Check(Fly(-3000, 0), chain, true));
        Assert.Single(rules.Check(Fly(-900, 0), chain, true));
    }

    [Fact]
    public void A_group_is_named_after_the_structure_with_the_most_turrets()
    {
        var near = Base(range: 600);
        near.Turrets = 4;
        var main = Base(x: 1200, id: 2, range: 700);
        main.Turrets = 30;
        var w = Assert.Single(new ThreatRules().Check(Fly(-700, 0), [near, main], true));
        Assert.Equal(2, w.Lead.Id);
        // distance and range are the near one's: its reach comes first
        Assert.Equal(700, w.Distance, 0);
        Assert.Equal(600, w.Range);
    }

    [Fact]
    public void Wrap_width_follows_the_planet_size()
    {
        Assert.Equal(16384, WorldWrap.Width(3));
        Assert.Equal(32768, WorldWrap.Width(4));
        Assert.Equal(0, WorldWrap.Width(0));
        Assert.Equal(-200, WorldWrap.Delta(16184, 16384));
        Assert.Equal(16184, WorldWrap.Delta(16184, 0));
    }

    [Fact]
    public void A_target_just_across_the_map_edge_is_seen()
    {
        // size 3: edges at ±8192. Flying east at 7300, the base sits at -8000: 1084 m ahead, across the edge
        var rules = new ThreatRules { Width = 16384 };
        var w = Assert.Single(rules.Check(Fly(7300, 100), [Base(x: -8000)], true));
        Assert.Equal(1084, w.Distance, 0);
        Assert.Equal(0.84, w.EtaSeconds, 2);
        Assert.Empty(new ThreatRules().Check(Fly(7300, 100), [Base(x: -8000)], true));
    }

    [Fact]
    public void A_base_straddling_the_edge_is_one_group()
    {
        var rules = new ThreatRules { Width = 16384 };
        var w = Assert.Single(rules.Check(Fly(7300, 0), [Base(x: 8000), Base(x: -8000, id: 2)], true));
        Assert.Equal(1, w.Others);
        // crossed over: still at the same base, no second warning
        Assert.Empty(rules.Check(Fly(-8100, 0), [Base(x: 8000), Base(x: -8000, id: 2)], true));
    }

    [Fact]
    public void Crossing_the_edge_keeps_the_velocity()
    {
        var t = new Track { Width = 16384 };
        t.Add(0, 8100, 0, 0);
        t.Add(2, 8190, 0, 0);
        t.Add(4, -8104, 0, 0);
        Assert.Equal(45, t.Velocity().x, 0);
    }

    [Fact]
    public void A_teleport_resets_the_velocity()
    {
        var t = Fly(-9000, 100);
        t.Add(1026, 0, 0, 0);
        Assert.Equal((0, 0, 0), t.Velocity());
    }
}

public class DroneRulesTests
{
    [Fact]
    public void Called_once_after_the_wave_has_gathered()
    {
        var r = new DroneRules();
        Assert.Null(r.Check(0, 2));
        Assert.Null(r.Check(2, 3));
        Assert.Equal(4, r.Check(4, 4));
        Assert.Null(r.Check(6, 5));
    }

    [Fact]
    public void Armed_again_only_after_90_quiet_seconds()
    {
        var r = new DroneRules();
        r.Check(0, 2);
        Assert.Equal(2, r.Check(4, 2));
        Assert.Null(r.Check(80, 0));
        Assert.Null(r.Check(90, 1));  // back after 86 s: restarts the quiet time
        Assert.Null(r.Check(170, 0));
        Assert.Null(r.Check(178, 1)); // 88 s after the last one seen
        Assert.Null(r.Check(268, 3)); // 90 s: a new wave, gathering
        Assert.Equal(3, r.Check(272, 3));
    }

    [Fact]
    public void A_drone_gone_before_the_call_out_does_not_count()
    {
        var r = new DroneRules();
        Assert.Null(r.Check(0, 1));
        Assert.Null(r.Check(2, 0));
        Assert.Null(r.Check(4, 1));
        Assert.Equal(1, r.Check(8, 1));
    }
}
