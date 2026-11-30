using System.Text.Json.Nodes;
using SssjServer.Game.Config;
using SssjServer.Game.Handlers;
using Xunit;

namespace SssjServer.Game.Tests;

public sealed class WeaponCalibrationTests
{
    private static async Task<FeatureHarness> Setup(string name, bool syntheticPool = true)
    {
        var h = await FeatureHarness.CreateAsync("calibration-" + name);
        h.Player.Items.Add(new Item { Guid = 5000, Genre = 2, Detail = 1, Particular = 6, Level = 1, Count = 1, EnhanceLevel = 20, BreakLevel = 1, LockOn = 1 });
        h.Player.Items.Add(new Item { Guid = 5001, Genre = 7, Detail = 8, Particular = 1, Level = 4, Count = 6 });
        h.Player.SetMoney(2, 10000);
        // Transaction tests use an explicitly synthetic pool. This is not evidence that the
        // real template SKills are calibration affixes; real resource tests leave it disabled.
        if (syntheticPool) h.Module.Rewards.WeaponCalibration!.Get(Target(h))!.CanGenerate = true;
        h.Module.FindFeature<WeaponFeature>()!.CalibrationDraw = max => max - 1;
        return h;
    }
    private static Item Target(FeatureHarness h) => h.Player.Items.Single(i => i.Guid == 5000);
    private static Task Send(FeatureHarness h, int cmd, string extra = "") => h.DispatchFunctionAsync(WeaponFeature.Function,
        "{\"nCmd\":" + cmd + ",\"nGuid\":5000" + extra + "}");
    private static int Error(FeatureHarness h) => JsonNode.Parse(h.LastOutbound.Json)!["nError"]!.GetValue<int>();
    private static (uint Id, uint Level, int Type)[] Skills(Item item) => item.Skills.Select(s => (s.SkillId, s.SkillLevel, s.SkillType)).ToArray();

    [Fact]
    public async Task RollPersistsNativeType4ConsumesExactCostsAndKeepsOriginalUntilChoice()
    {
        using var h = await Setup("roll"); var target = Target(h); await Send(h, 4);
        Assert.Equal(0, Error(h)); Assert.Equal(7500, h.Player.GetMoney(2));
        Assert.Equal(3u, h.Player.Items.Single(i => i.Guid == 5001).Count);
        Assert.Equal(new uint[] { 40151, 40076, 40077 }, target.Skills.Where(s => s.SkillType == 2).Select(s => s.SkillId));
        Assert.All(target.Skills.Where(s => s.SkillType == 2), s => Assert.Equal(1u, s.SkillLevel));
        Assert.Equal(new uint[] { 40076, 40077 }, target.Skills.Where(s => s.SkillType == 4).Select(s => s.SkillId));
        Assert.All(target.Skills.Where(s => s.SkillType == 4), s => Assert.Equal(10u, s.SkillLevel));
        Assert.Equal(Skills(target), Skills(h.Module.Store.Load(h.Player.Account)!.Items.Single(i => i.Guid == 5000)));
        Assert.Equal(20u, target.EnhanceLevel); Assert.Equal(1u, target.BreakLevel); Assert.Equal(1u, target.LockOn);
        Assert.True(await h.WaitForPfAsync(1031));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ChoiceKeepsOrReplacesAdditionalOnlyAndRetryDoesNotCharge(int select)
    {
        using var h = await Setup("choice" + select); await Send(h, 4); var target = Target(h);
        var fixedSkill = target.Skills.Single(s => s.SkillType == 2 && s.SkillId == 40151); fixedSkill.SkillLevel = 3;
        await Send(h, 5, ",\"nSelect\":" + select); Assert.Equal(0, Error(h));
        Assert.DoesNotContain(target.Skills, s => s.SkillType == 4); Assert.Same(fixedSkill, target.Skills.First(s => s.SkillType == 2));
        Assert.Equal(3u, fixedSkill.SkillLevel);
        Assert.All(target.Skills.Where(s => s.SkillType == 2 && s.SkillId != 40151), s => Assert.Equal(select == 2 ? 10u : 1u, s.SkillLevel));
        var skills = Skills(target); await Send(h, 5, ",\"nSelect\":" + select);
        Assert.Equal(skills, Skills(target)); Assert.Equal(7500, h.Player.GetMoney(2));
    }

    [Fact]
    public async Task PendingRetriesAndConcurrentRequestsCannotRerollOrDoubleCharge()
    {
        using var h = await Setup("parallel");
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Send(h, 4))));
        var skills = Skills(Target(h)); Assert.Equal(7500, h.Player.GetMoney(2));
        h.Module.FindFeature<WeaponFeature>()!.CalibrationDraw = _ => 0;
        await Send(h, 4); Assert.Equal(skills, Skills(Target(h))); Assert.Equal(7500, h.Player.GetMoney(2));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MissingGoldMaterialsOrLockedMaterialRejectWithoutAnyMutation(int variant)
    {
        using var h = await Setup("cost" + variant);
        if (variant == 0) h.Player.SetMoney(2, 2499);
        if (variant == 1) h.Player.Items.Single(i => i.Guid == 5001).Count = 2;
        if (variant == 2) h.Player.Items.Single(i => i.Guid == 5001).LockOn = 1;
        var before = Skills(Target(h)); int money = h.Player.GetMoney(2); var inventory = h.Player.Items.Select(i => (i.Guid, i.Count)).ToArray();
        await Send(h, 4); Assert.NotEqual(0, Error(h)); Assert.Equal(before, Skills(Target(h)));
        Assert.Equal(money, h.Player.GetMoney(2)); Assert.Equal(inventory, h.Player.Items.Select(i => (i.Guid, i.Count)));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("5000.5")]
    [InlineData("\"5000\"")]
    [InlineData("4294967296")]
    public async Task InvalidGuidCannotTargetARealWeapon(string value)
    {
        using var h = await Setup("guid");
        await h.DispatchFunctionAsync(WeaponFeature.Function, "{\"nCmd\":4,\"nGuid\":" + value + "}");
        Assert.NotEqual(0, Error(h)); Assert.Equal(10000, h.Player.GetMoney(2)); Assert.Empty(Target(h).Skills);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task InvalidSelectionKeepsPendingAndOriginal(int selection)
    {
        using var h = await Setup("selection"); await Send(h, 4); var before = Skills(Target(h));
        await Send(h, 5, ",\"nSelect\":" + selection); Assert.NotEqual(0, Error(h)); Assert.Equal(before, Skills(Target(h)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRequiredSaveRollsBackRollOrChoiceAndDiskBytes(bool choice)
    {
        using var h = await Setup("save"); if (choice) await Send(h, 4); else h.Module.Store.Save(h.Player);
        string file = Path.Combine(h.Module.Store.DirectoryPath, h.Player.Account + ".player.json"); string disk = File.ReadAllText(file);
        var before = Skills(Target(h)); var inventory = h.Player.Items.Select(i => (i.Guid, i.Count)).ToArray(); int gold = h.Player.GetMoney(2);
        Directory.CreateDirectory(file + ".tmp");
        try
        {
            await Send(h, choice ? 5 : 4, choice ? ",\"nSelect\":2" : "");
            Assert.NotEqual(0, Error(h)); Assert.Equal(before, Skills(Target(h))); Assert.Equal(gold, h.Player.GetMoney(2));
            Assert.Equal(inventory, h.Player.Items.Select(i => (i.Guid, i.Count))); Assert.Equal(disk, File.ReadAllText(file));
        }
        finally { Directory.Delete(file + ".tmp"); }
    }

    [Fact]
    public async Task SplitMaterialStacksDeleteOnlyConsumedInstances()
    {
        using var h = await Setup("split"); h.Player.Items.Single(i => i.Guid == 5001).Count = 1;
        h.Player.Items.Add(new Item { Guid = 5002, Genre = 7, Detail = 8, Particular = 1, Level = 4, Count = 4 });
        await Send(h, 4); Assert.Equal(0, Error(h)); Assert.DoesNotContain(h.Player.Items, i => i.Guid == 5001);
        Assert.Equal(2u, h.Player.Items.Single(i => i.Guid == 5002).Count); Assert.True(await h.WaitForPfAsync(1032));
    }

    [Fact]
    public async Task ExistingUpgradesAndOtherEquipmentStateSurviveLoginInitialization()
    {
        using var h = await Setup("prepare"); var item = Target(h);
        item.Skills.Add(new() { SkillId = 40151, SkillLevel = 4, SkillType = 2 });
        item.Inlay = new() { Barrel = 123 }; var oldInlay = item.Inlay;
        h.RunPrepareHooks(); Assert.Equal(4u, item.Skills.First(s => s.SkillType == 2).SkillLevel); Assert.Same(oldInlay, item.Inlay);
        var after = Skills(item); h.RunPrepareHooks(); Assert.Equal(after, Skills(item));
        Assert.Equal(20u, item.EnhanceLevel); Assert.Equal(1u, item.BreakLevel);
    }

    [Fact]
    public async Task NormalRewardAcquisitionHasUsableConfiguredAdditionalSkills()
    {
        using var h = await Setup("reward");
        h.Module.Rewards.Grant(h.Player, new[] { new[] { 2, 1, 6, 1, 1 } }, RewardSource.Extra);
        var item = h.Player.Items.Last(i => i.Genre == 2); Assert.NotEqual(5000u, item.Guid);
        Assert.Equal(new uint[] { 40151, 40076, 40077 }, item.Skills.Where(s => s.SkillType == 2).Select(s => s.SkillId));
    }

    [Fact]
    public void AllOriginalWeaponRowsHaveBoundedConfiguredSlots()
    {
        var table = WeaponCalibrationTable.Load(TestPaths.SettingDir);
        var raw = SettingTable.Load(Path.Combine(TestPaths.SettingDir, "Weapon.txt"))!; int seen = 0;
        foreach (var row in raw.Rows.Where(row => raw.Int(row, "Genre") == 2))
        {
            var item = new Item { Genre = 2, Detail = (uint)raw.Int(row, "Detail"), Particular = (uint)raw.Int(row, "Particular"), Level = (uint)raw.Int(row, "Level") };
            var rule = Assert.IsType<WeaponCalibrationTable.Row>(table.Get(item));
            var skills = Assert.IsType<List<ItemSkill>>(WeaponCalibration.Baseline(item, rule));
            Assert.False(rule.CanGenerate);
            Assert.Equal(rule.Fixed.Count, skills.Count(s => s.SkillType == 2));
            Assert.DoesNotContain(skills, s => rule.Additional.Contains((int)s.SkillId));
            Assert.InRange(rule.Additional.Count, 1, 2); seen++;
        }
        Assert.Equal(140, seen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealUnverifiedPoolRejectsGenerationWithoutDrawingSavingOrCharging(bool existingLocalResult)
    {
        using var h = await Setup("unverified-" + existingLocalResult, syntheticPool: false);
        var target = Target(h); var rule = h.Module.Rewards.WeaponCalibration!.Get(target)!;
        if (existingLocalResult)
        {
            foreach (int id in rule.Fixed) target.Skills.Add(new() { SkillType = 2, SkillId = (uint)id, SkillLevel = 3 });
            foreach (int id in rule.Additional) target.Skills.Add(new() { SkillType = 2, SkillId = (uint)id, SkillLevel = 9 });
        }
        h.Module.Store.Save(h.Player);
        string file = Path.Combine(h.Module.Store.DirectoryPath, h.Player.Account + ".player.json");
        byte[] disk = File.ReadAllBytes(file); var before = Skills(target); var originalSkills = target.Skills;
        h.Module.FindFeature<WeaponFeature>()!.CalibrationDraw = _ => throw new Exception("Must not draw");
        await Send(h, 4);
        Assert.NotEqual(0, Error(h)); Assert.Equal(10000, h.Player.GetMoney(2));
        Assert.Equal(6u, h.Player.Items.Single(i => i.Guid == 5001).Count);
        Assert.Same(originalSkills, target.Skills); Assert.Equal(before, Skills(target));
        Assert.Equal(disk, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ExistingPaidCandidateRemainsRetryableAndSelectableWithGenerationDisabled(int select)
    {
        using var h = await Setup("disabled-pending-" + select); await Send(h, 4);
        var target = Target(h); var rule = h.Module.Rewards.WeaponCalibration!.Get(target)!;
        rule.CanGenerate = false; var pending = Skills(target);
        h.Module.FindFeature<WeaponFeature>()!.CalibrationDraw = _ => throw new Exception("Must not reroll pending");
        await Send(h, 4); Assert.Equal(0, Error(h)); Assert.Equal(pending, Skills(target));
        await Send(h, 5, ",\"nSelect\":" + select); Assert.Equal(0, Error(h));
        Assert.DoesNotContain(target.Skills, s => s.SkillType == 4);
        Assert.All(target.Skills.Where(s => s.SkillType == 2 && rule.Additional.Contains((int)s.SkillId)),
            s => Assert.Equal(select == 2 ? 10u : 1u, s.SkillLevel));
        Assert.Equal(7500, h.Player.GetMoney(2)); Assert.Equal(3u, h.Player.Items.Single(i => i.Guid == 5001).Count);
        await Send(h, 4); Assert.NotEqual(0, Error(h)); Assert.Equal(7500, h.Player.GetMoney(2));
    }

    [Fact]
    public async Task RealRewardsAndLoginDoNotInsertFiringSkillsIntoPassiveSlots()
    {
        using var h = await Setup("fixed-only", syntheticPool: false);
        h.RunPrepareHooks(); var rule = h.Module.Rewards.WeaponCalibration!.Get(Target(h))!;
        Assert.Equal(rule.Fixed.Select(i => (uint)i), Target(h).Skills.Where(s => s.SkillType == 2).Select(s => s.SkillId));
        h.Module.Rewards.Grant(h.Player, new[] { new[] { 2, 1, 6, 1, 1 } }, RewardSource.Extra);
        var granted = h.Player.Items.Last(i => i.Genre == 2);
        Assert.Equal(rule.Fixed.Select(i => (uint)i), granted.Skills.Where(s => s.SkillType == 2).Select(s => s.SkillId));
        foreach (int id in rule.Additional) Target(h).Skills.Add(new() { SkillType = 2, SkillId = (uint)id, SkillLevel = 8 });
        var before = Skills(Target(h)); h.RunPrepareHooks(); Assert.Equal(before, Skills(Target(h)));
    }

    [Fact]
    public async Task PendingRollCanBeRetriedAndChosenAfterRealStoreReload()
    {
        using var h = await Setup("restart"); await Send(h, 4);
        var loaded = h.Module.Store.Load(h.Player.Account)!; h.Session.Tag = loaded;
        var skills = Skills(loaded.Items.Single(i => i.Guid == 5000)); await Send(h, 4);
        Assert.Equal(7500, loaded.GetMoney(2)); Assert.Equal(skills, Skills(loaded.Items.Single(i => i.Guid == 5000)));
        await Send(h, 5, ",\"nSelect\":2"); Assert.Equal(0, Error(h));
        Assert.DoesNotContain(h.Module.Store.Load(h.Player.Account)!.Items.Single(i => i.Guid == 5000).Skills, s => s.SkillType == 4);
    }

    [Fact]
    public async Task PendingPaidResultCannotBeDestroyedByDecomposition()
    {
        using var h = await Setup("pending-decompose"); await Send(h, 4); Target(h).LockOn = 0;
        var skills = Skills(Target(h));
        await h.DispatchFunctionAsync(WeaponFeature.Function, "{\"nCmd\":2,\"tbGuid\":[5000]}");
        Assert.NotEqual(0, Error(h)); Assert.Equal(skills, Skills(Target(h))); Assert.Equal(7500, h.Player.GetMoney(2));
    }

    [Fact]
    public async Task TamperedPendingSkillCannotBeAdoptedOrOverwriteOriginal()
    {
        using var h = await Setup("tampered"); await Send(h, 4);
        Target(h).Skills.First(s => s.SkillType == 4).SkillId = 999999;
        var skills = Skills(Target(h)); await Send(h, 5, ",\"nSelect\":2");
        Assert.NotEqual(0, Error(h)); Assert.Equal(skills, Skills(Target(h)));
    }
}
