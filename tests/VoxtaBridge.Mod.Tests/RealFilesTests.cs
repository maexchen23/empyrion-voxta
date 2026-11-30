using VoxtaBridge;
using Xunit;
using Xunit.Abstractions;

namespace VoxtaBridge.Mod.Tests;

/// <summary>
/// Opt-in check against real game files (not in git: proprietary). Set GAMETEXT_CONTENT to a copy of the
/// game's Content folder and optionally GAMETEXT_SCENARIO to a scenario folder; otherwise this does nothing.
/// </summary>
public class RealFilesTests(ITestOutputHelper output)
{
    [Fact]
    public void Real_files_parse_and_resolve_known_items()
    {
        var content = Environment.GetEnvironmentVariable("GAMETEXT_CONTENT");
        if (string.IsNullOrEmpty(content)) return;
        var scenario = Environment.GetEnvironmentVariable("GAMETEXT_SCENARIO");

        var t = GameText.Load(content, scenario, output.WriteLine);
        output.WriteLine($"{t.LocalizationCount} texts, {t.EntryCount} items/blocks, {t.TokenCount} tokens");

        foreach (var n in new[] { "RadarSuitT1", "CombatKnife", "SurvivalTool", "Flashlight", "Token", "PistolT2", "OxygenBottleSmall", "AmmoBox", "HarvestController", "CargoBox" })
            output.WriteLine($"{n} -> {t.DisplayName(n) ?? "(none)"} | {t.Description(n) ?? "(no desc)"}");
        foreach (var id in new[] { 1, 120, 121 })
            output.WriteLine($"token {id} -> {t.GetToken(id)?.Name} | {t.GetToken(id)?.Description}");

        Assert.True(t.LocalizationCount > 1000);
        Assert.Equal("Combat Knife", t.DisplayName("CombatKnife"));
        Assert.True(t.IsToken("Token"));
    }

    [Fact]
    public void Real_files_enemy_classes()
    {
        var scenario = Environment.GetEnvironmentVariable("GAMETEXT_SCENARIO");
        var file = string.IsNullOrEmpty(scenario) ? null : Path.Combine(scenario, "Content", "Configuration", "EClassConfig.ecf");
        if (file == null || !File.Exists(file)) return;
        var c = new EnemyClasses();
        using (var r = new StreamReader(file)) c.Load(r);
        foreach (var n in new[] { "Eden_InfectedRunner", "ZiraxSentinelLaser", "ZiraxMinigun", "Mechanoid", "MechaBotTank", "AssaultMech", "GuardMech", "Eden_SmugglerBoss" })
            output.WriteLine($"{n}: {c.Hp(n)} HP, big {c.IsBig(n)}");
        Assert.True(c.Count > 500);
        Assert.False(c.IsBig("Mechanoid"));
        Assert.False(c.IsBig("ZiraxSentinelLaser"));
        Assert.True(c.IsBig("MechaBotTank"));
        Assert.True(c.IsBig("AssaultMech"));
    }

    [Fact]
    public void Real_files_ammo_and_weapons()
    {
        var content = Environment.GetEnvironmentVariable("GAMETEXT_CONTENT");
        if (string.IsNullOrEmpty(content)) return;
        var t = GameText.Load(content, Environment.GetEnvironmentVariable("GAMETEXT_SCENARIO"), _ => { });
        foreach (var ammo in new[] { "12.7x99mmBullet", "5.56mmBullet" })
            output.WriteLine($"{ammo} ({t.DisplayName(ammo)}) used by: " +
                             string.Join("; ", t.UsersOf(ammo).Select(u => $"{t.DisplayName(u)} [{u}]")));
        foreach (var w in new[] { "Minigun", "MinigunEpic", "Sniper2Epic", "TurretBaseMinigun", "WeaponSV02" })
            output.WriteLine($"{w} ({t.DisplayName(w)}) uses: {string.Join(", ", t.AmmoOf(w))}");
        Assert.Contains("5.56mmBullet", t.AmmoOf("Minigun"));
        Assert.Contains("12.7x99mmBullet", t.AmmoOf("TurretBaseMinigun"));
        foreach (var w in new[] { "AssaultRifle", "Minigun", "Pistol", "Shotgun", "Sniper", "TurretBaseMinigun" })
            output.WriteLine($"{w}: " + string.Join(", ", t.AmmoOf(w).Select(a => $"{a} x{t.MagazineOf(w, a)}")));
        Assert.Equal(30, t.MagazineOf("AssaultRifle", "5.56mmBullet"));
        Assert.Equal((250, true), t.Magazine("MinigunEpic", "PulseLaserChargeSS"));
        Assert.Equal((20, true), t.Magazine("LaserRifle", "PulseLaserChargeRifle"));
    }

    [Fact]
    public void Real_files_mining_contracts()
    {
        var scenario = Environment.GetEnvironmentVariable("GAMETEXT_SCENARIO");
        var dlg = string.IsNullOrEmpty(scenario) ? null : Path.Combine(scenario, "Content", "Configuration", "Dialogues.ecf");
        if (dlg == null || !File.Exists(dlg)) return;
        var m = new MiningContracts();
        using (var r = new StreamReader(dlg)) m.LoadDialogues(r);
        foreach (var c in m.All)
            output.WriteLine($"{c.TokenId} {c.Faction}: {string.Join(" + ", c.Ores.Select(o => $"{o.Count} {o.Item}"))} -> {c.Credits} CR, +{c.Reputation}");
        output.WriteLine($"cooldown {m.CooldownSeconds} s, offers by {m.OfferFaction} reputation, faction choice from {m.ChoiceFromTier}");
        Assert.True(m.Count >= 28);
        var mag = Assert.Single(m.Find("Magnesium", null, null));
        Assert.Equal(("Zirax Empire", 8000, 800000), (mag.Faction, mag.Ores[0].Count, mag.Credits));
        Assert.Equal(7200, m.CooldownSeconds);
        Assert.Equal("HonoredMin", m.ChoiceFromTier);
        var loot = Path.Combine(scenario!, "Content", "Configuration", "LootGroups.ecf");
        if (File.Exists(loot))
        {
            using (var r = new StreamReader(loot)) output.WriteLine($"weights: {m.LoadLootGroups(r)}");
            Assert.Equal(0.25, m.ByToken(6864)!.Weight); // Magmacite, rare
            Assert.Equal(0.5, m.ByToken(6860)!.Weight);
            Assert.Contains(m.All, c => c.Branch == "Colonist" && MiningContracts.FactionKeys(c).Contains("Colonists"));
        }
        output.WriteLine("offer entry dialogues: " + string.Join(", ", m.OfferEntryDialogues.OrderBy(x => x)));
        Assert.Contains("Eden_PolRefinery_Init", m.OfferEntryDialogues);
        output.WriteLine("hand-in entry dialogues: " + string.Join(", ", m.HandInEntryDialogues.OrderBy(x => x.Key).Select(x => x.Key + (x.Value != null ? $" [{x.Value}]" : ""))));
        Assert.Null(m.HandInEntryDialogues["Eden_PolRefinery_Init"]);
        Assert.Equal("Eden_Complete", m.HandInEntryDialogues["Eden_PolMinerMissionT2_Init"]);
        var pdaYaml = Path.Combine(scenario!, "Extras", "PDA", "PDA.yaml");
        if (File.Exists(pdaYaml))
        {
            var reps = new PdaRepeats();
            using (var r = new StreamReader(pdaYaml)) reps.LoadPda(r);
            using (var r = new StreamReader(Path.Combine(scenario!, "Extras", "PDA", "PDA.csv"))) reps.LoadTitles(r);
            using (var r = new StreamReader(dlg)) reps.LinkDialogues(r);
            foreach (var x in reps.All) output.WriteLine($"pda repeat {x.Chapter} '{x.Title}' {x.DelaySeconds} s, once per POI: {x.OncePerPoiVar}");
            var research = reps.Get("eden_pda_UuuGC")!;
            Assert.Equal(180 * 60, research.DelaySeconds);
            Assert.Equal("Research Unlock Points", research.Title);
            Assert.Equal("Eden_ResearchUPComplete", research.OncePerPoiVar);
        }
        using (var r = new StreamReader(dlg))
        {
            var drops = MiningContracts.DropContainerNames(r);
            output.WriteLine("hand-in containers: " + string.Join(", ", drops));
            Assert.Contains("CargoDrop", drops);
        }
    }
}
