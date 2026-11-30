using VoxtaBridge;
using Xunit;

public class AfflictionsConfigTests
{
    internal static Afflictions Load()
    {
        var a = new Afflictions();
        a.LoadEffects(new StringReader("""
            # Standard burn injury
            { StatusEffect Name: DermalBurn
              Duration: 180
              Type: bleeding
              NextIsWorse: true
              OnExpired: "InfectedWound"
              { Child Modify0
                Stat: health
                Amount: -1
              }
            }
            { StatusEffect Name: InfectedWound
              Duration: 600
              Type: bleeding
              OnExpired: "Sepsis"
              NextIsWorse: true
            }
            { StatusEffect Name: RadiationBurn
              Duration: 0
              BuffIf: varBodyRad > 1
              Type: radiation
            }
            { StatusEffect Name: MedikitSmallApplied
              Duration: 15.1
              Type: healthup
              { Child Modify0
                Stat: health
                Amount: 10
                Rate: 1
              }
            }
            { StatusEffect Name: WellFed
              Duration: 450
              Type: healthup
              { Child Modify0
                Stat: stamina
                ModifyMaxValue: 100
              }
            }
            """));
        a.LoadItems(new StringReader("""
            { +Item Id: 341, Name: Bandages, Ref: FoodTemplate
              MarketPrice: 73, display: true
              { Child 0
                Class: Eat
                AddHealth: 0
                Buff: MedikitBandages
                Debuff: "OpenWound", display: EffectiveAgainst
              }
            }
            { +Item Id: 327, Name: Medikit01, Ref: FoodTemplate         #TraumaKit
              MarketPrice: 1427, display: true
              { Child 0
                Class: Eat
                Buff: MedikitSmallApplied
                Debuff: "OpenWound,InfectedWound,DermalBurn,BrokenBone,Frostbite,Sepsis", display: EffectiveAgainst
              }
            }
            { +Item Id: 379, Name: AntibioticOintment, Ref: FoodTemplate
              MarketPrice: 300
              { Child 0
                Class: Eat
                BuffMod: "InfectedWound, -0.25, -0.5, true; DermalBurn, -0.25, -0.5, true"
                Debuff: DermalBurn, display: EffectiveAgainst
              }
            }
            { +Item Id: 1, Name: Pistol
              MarketPrice: 50
            }
            """));
        return a;
    }

    [Fact]
    public void Effects_TopLevelValues()
    {
        var a = Load();
        var burn = a.Effects["DermalBurn"];
        Assert.Equal(180, burn.Duration);
        Assert.Equal("InfectedWound", burn.OnExpired);
        Assert.True(burn.NextIsWorse);
        Assert.True(a.Effects["MedikitSmallApplied"].Healing);
        Assert.False(burn.Healing);                      // loses health
        Assert.False(a.Effects["WellFed"].Healing);      // "healthup" too, but only raises max stamina
        Assert.Equal(450, a.Effects["WellFed"].Duration); // child values don't leak into the effect
    }

    [Fact]
    public void Cures_CheapestFirst_EasersSeparate()
    {
        var a = Load();
        Assert.Equal(["AntibioticOintment", "Medikit01"], a.CuresFor("DermalBurn").Select(i => i.Name));
        Assert.Equal(["Medikit01"], a.CuresFor("InfectedWound").Select(i => i.Name));
        Assert.Equal(["AntibioticOintment"], a.EasersFor("InfectedWound").Select(i => i.Name));
        Assert.Equal(["Bandages", "Medikit01"], a.CuresFor("OpenWound").Select(i => i.Name));
        Assert.True(a.IsAffliction("InfectedWound"));
        Assert.False(a.IsAffliction("WellFed"));
        Assert.DoesNotContain(a.Items, i => i.Name == "Pistol");
    }
}

public class PlayerEffectsTests
{
    static byte[] Hex(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(h => Convert.ToByte(h, 16)).ToArray();

    // two effect records as the game wrote them (dev save, 2026-11-29): Dermal Burn 131.7 of 180 s, Infected Wound 0 of 600 s
    static readonly byte[] File = Hex(
        "00 00 00 02 00 00 00 03 00 00 01 00 00 00 01 14 b4 03 43 00 00 34 43 01 00 00 00 00 02 00 00 00 00 00 00 00 02 00 00 01 00 00 00 03 00 00 00 " +
        "0a 44 65 72 6d 61 6c 42 75 72 6e 00 00 00 00 00 00 " +
        "00 00 00 00 03 00 00 01 00 00 00 01 00 00 00 00 00 00 16 44 01 00 00 00 00 02 00 00 00 00 00 00 00 00 00 00 03 00 00 00 " +
        "0d 49 6e 66 65 63 74 65 64 57 6f 75 6e 64 00 00 00");

    [Fact]
    public void Parse_RealRecords()
    {
        var effects = PlayerEffects.Parse(File, AfflictionsConfigTests.Load().Effects);
        Assert.Equal(2, effects.Count);
        var burn = Assert.Single(effects, e => e.Name == "DermalBurn");
        Assert.Equal(131.7, burn.Elapsed, 1);
        Assert.Equal(180, burn.Duration);
        var infected = Assert.Single(effects, e => e.Name == "InfectedWound");
        Assert.Equal(0, infected.Elapsed);
    }

    [Fact]
    public void Parse_Untimed_ByTheEntryMarker()
    {
        // Radiation Burn as written in a dev save (2026-11-30): no timer, no floats, the int32 3 right before the name
        var real = Hex("01 00 00 00 03 00 00 00 0d 52 61 64 69 61 74 69 6f 6e 42 75 72 6e 00 00 00 00");
        var burn = Assert.Single(PlayerEffects.Parse(real, AfflictionsConfigTests.Load().Effects));
        Assert.Equal("RadiationBurn", burn.Name);
        Assert.True(burn.Untimed);
        // the same name without the marker (e.g. inside other text) doesn't count
        Assert.Empty(PlayerEffects.Parse(Hex("01 00 00 00 07 00 00 00 0d 52 61 64 69 61 74 69 6f 6e 42 75 72 6e 00"), AfflictionsConfigTests.Load().Effects));
    }

    [Fact]
    public void Parse_NothingFits_Empty()
    {
        Assert.Empty(PlayerEffects.Parse(Hex("0a 44 65 72 6d 61 6c 42 75 72 6e"), AfflictionsConfigTests.Load().Effects));
        Assert.Empty(PlayerEffects.Parse(null, AfflictionsConfigTests.Load().Effects));
    }
}

public class AfflictionWatchTests
{
    [Fact]
    public void After1Min_CureOrNot_OncePerInstance()
    {
        var w = new AfflictionWatch();
        Assert.False(w.Due("InfectedWound", 45));
        Assert.True(w.Due("InfectedWound", 65));
        Assert.False(w.Due("InfectedWound", 200));   // once
        Assert.True(w.Due("DermalBurn", 90));        // also when a cure is carried
        w.Keep(["DermalBurn"]);                      // the wound healed
        Assert.True(w.Due("InfectedWound", 70));     // a new one
        Assert.False(w.Due("InfectedWound", 10));    // timer restarted …
        Assert.True(w.Due("InfectedWound", 61));     // … so it's another instance
    }
}

public class StaleEffectTests
{
    [Fact]
    public void ListedButPastItsTime_IsNotCalledOutAgain()
    {
        // a Fever left in the player file at 86/90 s: each rewrite made it look fresh again (four call-outs in 2 min)
        var w = new AfflictionWatch();
        Assert.True(w.Due("Fever", 86));
        w.Keep(["Fever"]);                           // past its time, but still in the file
        Assert.False(w.Due("Fever", 86));            // next write: same entry, no new call-out
        w.Keep(["Fever"]);
        Assert.False(w.Due("Fever", 88));
        w.Keep([]);                                  // gone from the file
        Assert.True(w.Due("Fever", 70));             // a later fever is called out again
    }

    [Fact]
    public void TwoEntriesForOneEffect_TheNewestCounts()
    {
        var parsed = new List<ActiveEffect>
        {
            new() { Name = "MedikitLargeApplied", Elapsed = 7, Duration = 10.1 },
            new() { Name = "MedikitLargeApplied", Elapsed = 0, Duration = 10.1 },
            new() { Name = "DermalBurn", Elapsed = 9, Duration = 180 },
        };
        var newest = PlayerEffects.Newest(parsed);
        Assert.Equal(2, newest.Count);
        Assert.Equal(0, newest.Single(e => e.Name == "MedikitLargeApplied").Elapsed);
    }
}

public class StatusEffectCommandTests
{
    [Theory]
    [InlineData("list", null, "se -l")]
    [InlineData("remove", "InfectedWound", "se InfectedWound -r")]
    [InlineData("Remove", " OpenWound ", "se OpenWound -r")]
    [InlineData("remove", null, null)]
    [InlineData("remove", "Open Wound", null)]          // one name only
    [InlineData("remove", "x -rma", null)]              // no smuggled flags
    [InlineData("remove", "x; gm", null)]
    [InlineData("add", "WellFed", "se WellFed")]       // buff items
    [InlineData("add", "x -e 5", null)]                 // not on another entity
    [InlineData("add", "-rma", null)]
    [InlineData("clear", null, null)]
    public void OnlyListAddRemoveByName(string action, string effect, string expected) =>
        Assert.Equal(expected, StatusEffectCommand.Build(action, effect));

    [Theory]
    [InlineData("se -l", true)]
    [InlineData("se WellFed", true)]
    [InlineData("se OpenWound -r", true)]
    [InlineData("se -rma", false)]
    [InlineData("se WellFed -e 4080", false)]
    [InlineData("se  OpenWound -r", false)]
    [InlineData("gm", false)]
    [InlineData(null, false)]
    public void PlayfieldCheck(string command, bool allowed) => Assert.Equal(allowed, StatusEffectCommand.Allowed(command));
}

public class MedChoiceTests
{
    static Afflictions Load()
    {
        var a = new Afflictions();
        a.LoadEffects(new StringReader("""
            { StatusEffect Name: MedikitBandages
              Duration: 10.1
              Type: healthup
              { Child Modify0
                Stat: health
                Amount: 10
                Rate: 1
              }
            }
            { StatusEffect Name: MedikitSmallApplied
              Duration: 15.1
              Type: healthup
              { Child Modify0
                Stat: health
                Amount: 10
                Rate: 1
              }
            }
            { StatusEffect Name: MedikitLargeApplied
              Duration: 10.1
              Type: healthup
              { Child Modify0
                Stat: health
                Amount: 25
                Rate: 1
              }
            }
            { StatusEffect Name: Eden_HealthRegenerationSlow
              Duration: 900
              Type: healthup
              { Child Modify0
                Stat: health
                Amount: 10
                Rate: 5
              }
            }
            { StatusEffect Name: OpenWound
              Duration: 300
            }
            { StatusEffect Name: FoodPoisoning
              Duration: 300
            }
            { StatusEffect Name: WellFed
              Duration: 450
              Type: healthup
            }
            """));
        a.LoadItems(new StringReader("""
            { +Item Id: 341, Name: Bandages
              MarketPrice: 73
              { Child 0
                Buff: MedikitBandages
                Debuff: "OpenWound", display: EffectiveAgainst
              }
            }
            { +Item Id: 379, Name: AntibioticOintment
              MarketPrice: 300
              { Child 0
                AddHealth: 35, display: HealthValue
                Debuff: "DermalBurn,Frostbite", display: EffectiveAgainst
              }
            }
            { +Item Id: 3221, Name: Eden_BandagesT2
              MarketPrice: 282
              { Child 0
                AddHealth: 100, display: HealthValue
                Buff: MedikitBandages
                Debuff: "OpenWound", display: EffectiveAgainst
              }
            }
            { +Item Id: 329, Name: Medikit04
              MarketPrice: 390
              { Child 0
                Buff: MedikitLargeApplied
                Debuff: "OpenWound", display: EffectiveAgainst
              }
            }
            { +Item Id: 327, Name: Medikit01
              MarketPrice: 1427
              { Child 0
                Buff: MedikitSmallApplied
                Debuff: "OpenWound,InfectedWound", display: EffectiveAgainst
              }
            }
            { +Item Id: 3220, Name: Eden_EmergencyLifeSupport
              MarketPrice: 50000
              { Child 0
                AddHealth: 500, display: HealthValue
                Debuff: "OpenWound,InfectedWound", display: EffectiveAgainst
              }
            }
            { +Item Id: 3350, Name: Eden_RegenKit
              { Child 0
                AddHealth: 25, display: HealthValue
                Buff: Eden_HealthRegenerationSlow
              }
            }
            { +Item Id: 313, Name: Stew
              MarketPrice: 324
              { Child 0
                AddHealth: 90, display: HealthValue
                AddFood: 298, display: FoodValue
                Buff: WellFed
              }
            }
            { +Item Id: 302, Name: Meat
              MarketPrice: 72
              { Child 0
                AddHealth: 15, display: HealthValue
                Buff: FoodPoisoning
              }
            }
            { +Item Id: 334, Name: AntibioticPills
              MarketPrice: 116
              { Child 0
                Debuff: "InfectedWound", display: EffectiveAgainst
              }
            }
            { +Item Id: 9, Name: Cure4FoodPoisoning
              MarketPrice: 50
              { Child 0
                Debuff: "FoodPoisoning", display: EffectiveAgainst
              }
            }
            """));
        return a;
    }

    static List<MedItem> Carry(Afflictions a, params string[] names) => names.Select(a.Item).ToList();

    [Fact]
    public void QuickHeal_InstantPlusRegenWithin30s()
    {
        var a = Load();
        Assert.Equal(101, MedChoice.QuickHeal(a.Item("Bandages"), a), 0);          // 10/s for 10.1 s
        Assert.Equal(201, MedChoice.QuickHeal(a.Item("Eden_BandagesT2"), a), 0);   // +100 instant
        Assert.Equal(252.5, MedChoice.QuickHeal(a.Item("Medikit04"), a), 1);
        Assert.Equal(85, MedChoice.QuickHeal(a.Item("Eden_RegenKit"), a), 0);       // 25 + 2/s for 30 s (of 15 min)
        Assert.Equal(327, a.Item("Medikit01").Id);
    }

    [Fact]
    public void Medical_NotFoodNorHarmful()
    {
        var a = Load();
        Assert.True(MedChoice.IsMedical(a.Item("Bandages"), a));
        Assert.True(MedChoice.IsMedical(a.Item("AntibioticPills"), a));
        Assert.False(MedChoice.IsMedical(a.Item("Stew"), a));    // food: only when named
        Assert.False(MedChoice.IsMedical(a.Item("Meat"), a));    // gives food poisoning
    }

    [Fact]
    public void Rare_ByPriceAndList_ConfigCanChange()
    {
        var a = Load();
        var p = new MedPolicy();
        Assert.True(p.IsRare(a.Item("Eden_EmergencyLifeSupport")));
        Assert.False(p.IsRare(a.Item("Medikit01")));
        p.Add("Medikit01, !Eden_EmergencyLifeSupport");
        Assert.True(p.IsRare(a.Item("Medikit01")));
        Assert.False(p.IsRare(a.Item("Eden_EmergencyLifeSupport")));
    }

    [Theory]
    // max 500: target 400, overheal limit 150 (up to 650)
    [InlineData(250, "Bandages,Eden_BandagesT2,Medikit04", "Eden_BandagesT2")]   // 250+101 < 400; +201 = 451 → smallest reaching 80 %
    [InlineData(150, "Bandages,Eden_BandagesT2,Medikit04", "Medikit04")]         // only the Health Pack reaches 400
    [InlineData(100, "Bandages,Eden_BandagesT2", "Eden_BandagesT2")]             // none reaches 80 %: the biggest
    [InlineData(250, "Bandages,Eden_EmergencyLifeSupport", "Bandages")]          // the rare one isn't used without being named
    [InlineData(250, "Stew", null)]                                              // food isn't used by itself
    [InlineData(450, "Bandages,Medikit04", "Bandages")]                          // 550 ≤ 650 fine
    public void ForHealth(int health, string carried, string expected)
    {
        var a = Load();
        Assert.Equal(expected, MedChoice.ForHealth(health, 500, Carry(a, carried.Split(',')), a, new MedPolicy())?.Name);
    }

    [Fact]
    public void CureThatHealsALittle_IsNoHealingItem()
    {
        var a = Load();
        Assert.Equal(35, MedChoice.QuickHeal(a.Item("AntibioticOintment"), a), 0);
        Assert.Equal(0, MedChoice.HealingAmount(a.Item("AntibioticOintment"), a));             // listed without HP
        Assert.Equal(101, MedChoice.HealingAmount(a.Item("Bandages"), a), 0);                  // cures too, but heals enough
        Assert.Null(MedChoice.ForHealth(100, 500, Carry(a, "AntibioticOintment"), a, new MedPolicy()));
        Assert.Equal("Bandages", MedChoice.ForHealth(100, 500, Carry(a, "AntibioticOintment", "Bandages"), a, new MedPolicy())?.Name);
    }

    [Fact]
    public void ForHealth_CheapestThatReaches_NotTheSmallest()
    {
        var a = Load();
        // dev run 2026-11-30: at 249 of 500 the Trauma Kit (151, 1,427) reached 80 % exactly and was used; the Health Pack
        // (252, 390) reaches too, within the overheal limit, and costs a quarter
        Assert.Equal("Medikit04", MedChoice.ForHealth(249, 500, Carry(a, "Medikit01", "Medikit04"), a, new MedPolicy())?.Name);
    }

    [Fact]
    public void ForHealth_TooMuchOverheal_TakesTheBiggestBelow()
    {
        var a = Load();
        // max 200: target 160, limit 260. At 60: Bandages → 161 reaches. At 100 with only Health Pack (352) and Regen Kit (185): 
        // Regen reaches 185 → fine. Health Pack alone overheals but is the only one: used anyway.
        Assert.Equal("Eden_RegenKit", MedChoice.ForHealth(100, 200, Carry(a, "Medikit04", "Eden_RegenKit"), a, new MedPolicy())?.Name);
        Assert.Equal("Medikit04", MedChoice.ForHealth(100, 200, Carry(a, "Medikit04"), a, new MedPolicy())?.Name);
        // at 10 of 200: Bandages (111) below target, Health Pack (262) reaches but overheals 62 > 60 → Bandages
        Assert.Equal("Bandages", MedChoice.ForHealth(10, 200, Carry(a, "Bandages", "Medikit04"), a, new MedPolicy())?.Name);
    }

    [Fact]
    public void ForEffect_CheapestCure_RareOnlyIfAllowed()
    {
        var a = Load();
        var p = new MedPolicy();
        Assert.Equal("Bandages", MedChoice.ForEffect("OpenWound", Carry(a, "Medikit01", "Bandages"), p)?.Name);
        Assert.Equal("AntibioticPills", MedChoice.ForEffect("InfectedWound", Carry(a, "Medikit01", "AntibioticPills"), p)?.Name);
        Assert.Null(MedChoice.ForEffect("InfectedWound", Carry(a, "Eden_EmergencyLifeSupport"), p));
        Assert.Equal("Eden_EmergencyLifeSupport", MedChoice.ForEffect("InfectedWound", Carry(a, "Eden_EmergencyLifeSupport"), p, allowRare: true)?.Name);
    }
}
