using VoxtaBridge;
using Xunit;

public class EnemyClassesTests
{
    static EnemyClasses Load()
    {
        var c = new EnemyClasses();
        // base game first, then the scenario (replaces classes of the same name)
        c.Load(new StringReader("""
            { Entity Name: ZiraxSentinelLaser
              MaxHealth: 300
            }
            """));
        c.Load(new StringReader("""
            { +Entity Name: TotalHorror
              { Child 0
                MaxHealth: 999
              }
              MaxHealth: 150
            }
            { +Entity Name: Eden_InfectedRunner, Ref: TotalHorror
            }
            { +Entity Name: ZiraxSentinelLaser
              MaxHealth: 400
            }
            { Entity Name: MechaBotTank    # the tank
              MaxHealth: 10000
            }
            { Entity Name: Eden_DeadZiraxSoldierRed
              MaxHealth: 10000
            }
            { +Entity Name: Eden_SmugglerBoss
              MaxHealth: 3000
            }
            """));
        return c;
    }

    [Fact]
    public void Hp_InheritsThroughRef_AndTheScenarioWins()
    {
        var c = Load();
        Assert.Equal(150, c.Hp("Eden_InfectedRunner"));
        Assert.Equal(400, c.Hp("ZiraxSentinelLaser"));
        Assert.Null(c.Hp("Nope"));
    }

    [Fact]
    public void IsBig_ByBaseHp_CorpsesNever()
    {
        var c = Load();
        Assert.True(c.IsBig("MechaBotTank"));
        Assert.True(c.IsBig("Eden_SmugglerBoss"));
        Assert.False(c.IsBig("ZiraxSentinelLaser"));
        Assert.False(c.IsBig("Eden_DeadZiraxSoldierRed"));
        Assert.False(c.IsBig("Unknown"));
    }

    [Fact]
    public void Notable_CountsAsBig_WhateverTheHp()
    {
        var c = Load();
        c.Load(new StringReader("{ +Entity Name: LegacySoldierLR\n  MaxHealth: 1000\n}\n"));
        Assert.True(c.IsBig("LegacySoldierLR"));            // on the default list
        Assert.False(c.IsBig("ZiraxSentinelLaser"));
        c.AddNotable(" ZiraxSentinelLaser , ,Other");
        Assert.True(c.IsBig("ZiraxSentinelLaser"));         // added from the config
        Assert.False(c.IsBig("Eden_DeadZiraxSoldierRed"));  // corpses never
    }

    [Theory]
    [InlineData("Eden_ZiraxInfectedRed", "Zirax Infected Red")]
    [InlineData("MechaBotTank", "Mecha Bot Tank")]
    [InlineData("SoldierAlienAssaultRifle", "Soldier Alien Assault Rifle")]
    public void Tidy(string cls, string name) => Assert.Equal(name, EnemyClasses.Tidy(cls));
}

public class CombatRulesTests
{
    [Fact]
    public void TryActor_PlayerNpcAndStructure()
    {
        Assert.True(CombatRules.TryActor("'Player1', 4080", out var n, out var id, out var st));
        Assert.Equal(("Player1", 4080, false), (n, id, st));
        Assert.True(CombatRules.TryActor("'ZiraxSentinelLaser', 141028", out n, out id, out st));
        Assert.Equal(("ZiraxSentinelLaser", 141028, false), (n, id, st));
        Assert.True(CombatRules.TryActor("'Test Hauler', id=18001, cIdx=4", out n, out id, out st));
        Assert.Equal(("Test Hauler", 18001, true), (n, id, st));
        Assert.False(CombatRules.TryActor("567/R:0/D:480", out _, out _, out _));
        Assert.False(CombatRules.TryActor(null, out _, out _, out _));
    }

    [Fact]
    public void CountText()
    {
        Assert.Equal("", CombatRules.CountText([]));
        Assert.Equal("2 Mechanoid", CombatRules.CountText([("Mechanoid", 2)]));
        Assert.Equal("4 Sentinel, 2 Mechanoid and 1 Tank", CombatRules.CountText([("Tank", 1), ("Sentinel", 4), ("Mechanoid", 2)]));
        Assert.Equal("3 A, 2 B and 2 other", CombatRules.CountText([("A", 3), ("B", 2), ("C", 1), ("D", 1)], max: 2));
    }
}

public class PoiOwnerTests
{
    [Fact]
    public void Regenerated_BackToTheOriginalOwner_Resets()
    {
        var o = new PoiOwner();
        Assert.False(o.Update("24/0", true));
        Assert.False(o.Update("24/0", true));
        Assert.False(o.Update("255/0", false)); // core destroyed
        Assert.False(o.Update("255/0", false));
        Assert.True(o.Update("24/0", true));    // regenerated
        Assert.False(o.Update("24/0", true));
    }

    [Fact]
    public void ClaimedByAPlayer_DoesNotReset_ButALaterRegenerationDoes()
    {
        var o = new PoiOwner();
        o.Update("24/0", true);
        o.Update("255/0", false);
        Assert.False(o.Update("1/4080", true)); // a player placed a core
        Assert.False(o.Update("1/4080", true));
        Assert.False(o.Update("255/0", false));
        Assert.True(o.Update("24/0", true));
    }

    [Fact]
    public void FirstSeenWithoutCore_LearnsTheOwnerLater_WithoutReset()
    {
        var o = new PoiOwner();
        Assert.False(o.Update("255/0", false));
        Assert.Null(o.Original);
        Assert.False(o.Update("24/0", true));
        Assert.False(o.Update("24/0", true));
        Assert.Equal("24/0", o.Original);
    }
}

public class PoiClockTests
{
    [Fact]
    public void CountsNearby_PausesAway_StopsAtCoreDown()
    {
        var c = new PoiClock();
        c.Tick(2, 50, false);
        c.Tick(2, 999, false);
        c.Tick(2, 1500, false); // away: paused
        c.Tick(60, 10, false);  // a gap (disconnect): not counted
        c.Tick(2, 10, true);    // core down: stopped
        Assert.Equal(4, c.Seconds);
    }
}

public class BigEnemyWatchTests
{
    [Fact]
    public void EachBigOneOnce()
    {
        var w = new BigEnemyWatch();
        var first = w.Fresh([(1, true), (2, false), (3, true)], x => x.Item1, x => x.Item2);
        Assert.Equal([1, 3], first.Select(x => x.Item1));
        Assert.Empty(w.Fresh([(1, true), (3, true)], x => x.Item1, x => x.Item2));
        Assert.Equal([4], w.Fresh([(1, true), (4, true)], x => x.Item1, x => x.Item2).Select(x => x.Item1));
    }
}

public class AmmoWatchTests
{
    [Fact]
    public void WarnsAtTwoMagazines_RearmsAboveThree()
    {
        var w = new AmmoWatch();
        Assert.False(w.Check("Rifle", 100, 30));
        Assert.True(w.Check("Rifle", 60, 30));
        Assert.False(w.Check("Rifle", 10, 30));   // once
        Assert.False(w.Check("Rifle", 90, 30));   // not above three yet
        Assert.False(w.Check("Rifle", 91, 30));   // rearmed
        Assert.True(w.Check("Rifle", 55, 30));
        Assert.True(w.Check("Pistol", 0, 8));     // per weapon
        Assert.False(w.Check("Drill", 0, 0));     // no magazine
    }
}

public class FiringTrackerTests
{
    [Fact]
    public void TheWeaponWhoseAmmoDrops_IsHeld_DropsAreShots()
    {
        var t = new FiringTracker();
        Assert.Equal(0, t.Look([(0, 8301, 30), (1, 9001, 8)]));
        Assert.Null(t.Weapon);                                    // nothing fired yet
        Assert.Equal(5, t.Look([(0, 8301, 25), (1, 9001, 8)]));
        Assert.Equal(8301, t.Weapon);
        Assert.Equal(0, t.Look([(0, 8301, 30), (1, 9001, 8)]));  // reload
        Assert.Equal(2, t.Look([(0, 8301, 30), (1, 9001, 6)]));  // switched and fired
        Assert.Equal(9001, t.Weapon);
        Assert.Equal(0, t.Look([(3, 9001, 6), (0, 8301, 30)]));  // stack moved to another slot: no drop
        Assert.Equal(9001, t.Weapon);                             // still the last one fired
    }
}

public class BossWatchTests
{
    [Fact]
    public void StartedAtTheFirstHit_ThenHalf_EachOnce()
    {
        var w = new BossWatch();
        Assert.Null(w.Look("b", 6, 12500));        // first look
        Assert.Null(w.Look("b", 6, 12500));        // no damage taken
        Assert.Equal("started", w.Look("b", 100, 12500));
        Assert.Null(w.Look("b", 3000, 12500));
        Assert.Equal("half", w.Look("b", 6300, 12500));
        Assert.Null(w.Look("b", 12000, 12500));
        Assert.Equal(4, BossWatch.Percent(12000, 12500));
        Assert.Equal(100, BossWatch.Percent(6, 12500)); // absolute: starting damage barely shows
    }

    [Fact]
    public void BuiltInAlmostDestroyed_IsAProp_NeverAnnounced()
    {
        // Abandoned Factory: the Mechatank boss block sits at 2 % from the start and is finished by a scripted blast
        var w = new BossWatch();
        Assert.Null(w.Look("tank", 12250, 12500));
        Assert.True(w.IsProp("tank"));
        Assert.Null(w.Look("tank", 12400, 12500));   // hit: still no call-out
        Assert.False(w.IsProp("other"));
        Assert.Null(w.Look("proto", 0, 10000));
        Assert.False(w.IsProp("proto"));
    }

    [Fact]
    public void AlreadyBelowHalfWhenFirstSeen_NoHalfCallout()
    {
        var w = new BossWatch();
        Assert.Null(w.Look("b", 8000, 10000));
        Assert.Equal("started", w.Look("b", 8500, 10000));
        Assert.Null(w.Look("b", 9000, 10000));
    }
}

public class BossBlockNamesTests
{
    [Fact]
    public void FromTheBlockTable_LengthMustMatch()
    {
        // "<length><name><uint16 id>" entries as in R2BA_AbandonedFactory.epb, plus a stray "Boss" in other text
        var table = new List<byte>();
        void Entry(string name, int id) { table.Add((byte)name.Length); table.AddRange(System.Text.Encoding.ASCII.GetBytes(name)); table.Add((byte)(id & 0xff)); table.Add((byte)(id >> 8)); }
        Entry("SwitchLegacy", 3129); Entry("MechatankBoss", 3139); Entry("RocketBossGun", 3140); Entry("ProtoInfectorBoss", 3126);
        table.AddRange(System.Text.Encoding.ASCII.GetBytes("xx BigBoss yy"));
        var data = table.ToArray();
        Assert.Equal(["MechatankBoss", "ProtoInfectorBoss"], TraderIndex.BossBlockNames(data, data.Length));
    }

    [Fact]
    public void Turrets_ExactNames_BrokenDecorationIsNotATurret()
    {
        // R2BA_AbandonedPowerplant.epb: BrokenTurretAlien (id 2885 = 0x0B45, the 'E' a text match read as "TurretAlienE")
        var table = new List<byte>();
        void Entry(string name, int id) { table.Add((byte)name.Length); table.AddRange(System.Text.Encoding.ASCII.GetBytes(name)); table.Add((byte)(id & 0xff)); table.Add((byte)(id >> 8)); }
        Entry("BrokenTurretAlien", 2885); Entry("SentryGun03", 567); Entry("TurretEnemyLaser", 492); Entry("Eden_TurretTorpedo", 2063);
        var data = table.ToArray();
        // exact names (no "TurretAlienE"); the broken decoration is listed but has no weapon, so it gets no range
        Assert.Equal(["BrokenTurretAlien", "SentryGun03", "TurretEnemyLaser", "Eden_TurretTorpedo"], TraderIndex.TurretBlockNames(data, data.Length));
    }
}
