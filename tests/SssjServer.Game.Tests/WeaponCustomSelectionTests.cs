using System.Text.Json.Nodes;
using SssjServer.Game.Config;
using SssjServer.Game.Handlers;
using Xunit;

namespace SssjServer.Game.Tests;

public class WeaponCustomSelectionTests
{
    private const int PoolId = 700, ChoiceKey = 4701, TimeKey = 5701;
    private static WeaponGachaPool Pool() => WeaponGachaTable.Load(TestPaths.SettingDir)
        .Get(PoolId, DateTimeOffset.UtcNow.ToUnixTimeSeconds())!;
    private static string Request(int a = 3121, int b = 241) =>
        $"{{\"nId\":700,\"tbItems\":[{a},{b}]}}";

    [Fact]
    public async Task ReportedPairPersistsAndPushesTasksBeforeSuccessCallback()
    {
        using var h = await FeatureHarness.CreateAsync("weapon-choice-reported");
        Assert.True(WeaponForgeFeature.ValidWeaponChoice(Pool(), 3121 | 241 << 16));
        bool callback = false;
        h.LuaCalls.NtfS2CCallSender = async (_, function, payload) =>
        {
            Assert.Equal("SetWeaponCustomUp", function);
            Assert.Equal(700, JsonNode.Parse(payload)!["nId"]!.GetValue<int>());
            var saved = h.Module.Store.Load(h.Player.Account)!;
            Assert.Equal(3121 | 241 << 16, saved.GetTask(15, ChoiceKey));
            Assert.Equal(1, saved.GetTask(15, TimeKey));
            Assert.True(await h.WaitForPfAsync(1026));
            callback = true;
        };
        var inventory = h.Player.Items.Select(i => (i.Guid, i.Count)).ToArray();
        var money = h.Player.Money.OrderBy(k => k.Key).ToArray();
        await h.DispatchFunctionAsync("SetWeaponCustomUp", Request());
        Assert.True(callback);
        Assert.Equal(inventory, h.Player.Items.Select(i => (i.Guid, i.Count)).ToArray());
        Assert.Equal(money, h.Player.Money.OrderBy(k => k.Key).ToArray());
    }

    [Fact]
    public async Task RetriesIncludingReversedPairDoNotSpendAdditionalChoices()
    {
        using var h = await FeatureHarness.CreateAsync("weapon-choice-retry");
        await h.DispatchFunctionAsync("SetWeaponCustomUp", Request());
        for (int i = 0; i < 5; i++)
            await h.DispatchFunctionAsync("SetWeaponCustomUp", i % 2 == 0 ? Request() : Request(241, 3121));
        Assert.Equal(1, h.Player.GetTask(15, TimeKey));
        Assert.Equal(3121 | 241 << 16, h.Player.GetTask(15, ChoiceKey));
        Assert.Equal(6, h.Outbound.Count(o => o.Function == "SetWeaponCustomUp"));
    }

    [Fact]
    public async Task ConcurrentRetriesConsumeOneChoice()
    {
        using var h = await FeatureHarness.CreateAsync("weapon-choice-parallel");
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            h.DispatchFunctionAsync("SetWeaponCustomUp", Request()))));
        Assert.Equal(1, h.Player.GetTask(15, TimeKey));
        Assert.Equal(1, h.Module.Store.Load(h.Player.Account)!.GetTask(15, TimeKey));
    }

    [Fact]
    public async Task LimitedChangesRejectFurtherPairButAllowLastSuccessfulRetry()
    {
        using var h = await FeatureHarness.CreateAsync("weapon-choice-limit");
        var pool = Pool();
        Assert.Equal(4, pool.SetUpNum);
        int[] ids = pool.Entries.Values.Where(e => e.Rarity == 4 && e.IsPreview).Select(e => e.Id).ToArray();
        for (int i = 0; i < pool.SetUpNum; i++)
        {
            await h.DispatchFunctionAsync("SetWeaponCustomUp", Request(ids[0], ids[i + 1]));
            Assert.Equal(i + 1, h.Player.GetTask(15, TimeKey));
            Assert.Equal("SetWeaponCustomUp", h.LastOutbound.Function);
        }
        int value = h.Player.GetTask(15, ChoiceKey);
        await h.DispatchFunctionAsync("SetWeaponCustomUp", Request(ids[0], ids[1]));
        Assert.Contains("Game.Blocking.Hide()", h.LastOutbound.Json);
        Assert.Equal(value, h.Player.GetTask(15, ChoiceKey));
        await h.DispatchFunctionAsync("SetWeaponCustomUp", Request(ids[0], ids[4]));
        Assert.Equal("SetWeaponCustomUp", h.LastOutbound.Function);
        Assert.Equal(4, h.Player.GetTask(15, TimeKey));
        Assert.Equal(4, h.Module.Store.Load(h.Player.Account)!.GetTask(15, TimeKey));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"nId\":700}")]
    [InlineData("{\"nId\":700,\"tbItems\":{}}")]
    [InlineData("{\"nId\":700,\"tbItems\":[]}")]
    [InlineData("{\"nId\":700,\"tbItems\":[3121]}")]
    [InlineData("{\"nId\":700,\"tbItems\":[3121,241,131]}")]
    [InlineData("{\"nId\":700,\"tbItems\":[3121,3121]}")]
    [InlineData("{\"nId\":700,\"tbItems\":[0,241]}")]
    [InlineData("{\"nId\":700,\"tbItems\":[3121,-1]}")]
    [InlineData("{\"nId\":700,\"tbItems\":[65536,241]}")]
    [InlineData("{\"nId\":700,\"tbItems\":[3121,65535]}")]
    [InlineData("{\"nId\":700,\"tbItems\":[3121.5,241]}")]
    [InlineData("{\"nId\":700,\"tbItems\":[3121,null]}")]
    [InlineData("{\"nId\":700,\"tbItems\":[true,241]}")]
    [InlineData("{\"nId\":700.5,\"tbItems\":[3121,241]}")]
    [InlineData("{\"nId\":-1,\"tbItems\":[3121,241]}")]
    [InlineData("{\"nId\":2147483647,\"tbItems\":[3121,241]}")]
    [InlineData("{\"nId\":60535,\"tbItems\":[3121,241]}")]
    [InlineData("{\"nId\":9999,\"tbItems\":[3121,241]}")]
    [InlineData("{\"nId\":1,\"tbItems\":[3121,241]}")]
    public async Task InvalidRequestsAlwaysUnblockWithoutChangingState(string request)
    {
        using var h = await FeatureHarness.CreateAsync("weapon-choice-invalid");
        var tasks = h.Player.Tasks.OrderBy(k => k.Key).ToArray();
        await h.DispatchFunctionAsync("SetWeaponCustomUp", request);
        Assert.Equal(tasks, h.Player.Tasks.OrderBy(k => k.Key).ToArray());
        Assert.Contains("Game.Blocking.Hide()", h.LastOutbound.Json);
        Assert.DoesNotContain(h.Outbound, o => o.Function == "SetWeaponCustomUp");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedSaveRollsBackBothKeysAndDoesNotAcknowledgeSuccess(bool existing)
    {
        using var h = await FeatureHarness.CreateAsync("weapon-choice-save-failure");
        if (existing)
        {
            h.Player.SetTask(15, ChoiceKey, 1);
            h.Player.SetTask(15, TimeKey, 1);
        }
        h.Module.Store.Save(h.Player);
        string file = Path.Combine(h.Module.Store.DirectoryPath, h.Player.Account + ".player.json");
        string before = File.ReadAllText(file);
        Directory.CreateDirectory(file + ".tmp");
        var tasks = h.Player.Tasks.OrderBy(k => k.Key).ToArray();
        try
        {
            await h.DispatchFunctionAsync("SetWeaponCustomUp", Request());
            Assert.Equal(tasks, h.Player.Tasks.OrderBy(k => k.Key).ToArray());
            Assert.Equal(before, File.ReadAllText(file));
            Assert.Contains("Game.Blocking.Hide()", h.LastOutbound.Json);
            Assert.DoesNotContain(h.Outbound, o => o.Function == "SetWeaponCustomUp");
        }
        finally { Directory.Delete(file + ".tmp"); }
    }

    [Fact]
    public void ConditionalWeightsMatchClientAndKeepOtherStarsAndSharedConfigIntact()
    {
        var pool = Pool();
        var before = pool.Entries.Values.Select(e => (e.Id, e.RawRate, e.UpFlag, e.RateInStar)).ToArray();
        var selected = WeaponForgeFeature.WeaponWeights(pool, 4, 3121 | 241 << 16);
        Assert.Equal(.25, selected.Single(e => e.Entry.Id == 3121).Weight);
        Assert.Equal(.25, selected.Single(e => e.Entry.Id == 241).Weight);
        Assert.Equal(.5, selected.Where(e => e.Entry.Id != 3121 && e.Entry.Id != 241).Sum(e => e.Weight), 12);
        Assert.Equal(1, selected.Sum(e => e.Weight), 12);
        foreach (int star in new[] { 1, 2, 3 })
            Assert.All(WeaponForgeFeature.WeaponWeights(pool, star, 3121 | 241 << 16),
                e => Assert.Equal((double)e.Entry.RawRate, e.Weight));
        var secondPlayer = WeaponForgeFeature.WeaponWeights(pool, 4, 0);
        Assert.All(secondPlayer, e => Assert.Equal((double)e.Entry.RawRate, e.Weight));
        Assert.Equal(before, pool.Entries.Values.Select(e => (e.Id, e.RawRate, e.UpFlag, e.RateInStar)).ToArray());
    }

    [Fact]
    public void NonPreviewAndNonFourStarEntriesCannotBeSelected()
    {
        var pool = new WeaponGachaPool { Id = 700, JudgeType = 1 };
        pool.Entries[1] = new() { Id = 1, Rarity = 4, IsPreview = true };
        pool.Entries[2] = new() { Id = 2, Rarity = 4, IsPreview = false };
        pool.Entries[3] = new() { Id = 3, Rarity = 3, IsPreview = true };
        Assert.False(WeaponForgeFeature.ValidWeaponChoice(pool, 1 | 2 << 16));
        Assert.False(WeaponForgeFeature.ValidWeaponChoice(pool, 1 | 3 << 16));
    }

    [Fact]
    public async Task CustomPoolWithoutSelectionCannotChargeOrStartADraw()
    {
        using var h = await FeatureHarness.CreateAsync("weapon-choice-required");
        h.Player.AddItem(7, 7, 1, 4, 5);
        var tasks = h.Player.Tasks.OrderBy(k => k.Key).ToArray();
        var items = h.Player.Items.Select(i => (i.Guid, i.Count)).ToArray();
        await h.DispatchFunctionAsync("WeaponLogicMsg", "{\"nCmd\":0,\"Id\":700,\"isTen\":false}");
        Assert.True(JsonNode.Parse(h.LastOutbound.Json)!["nError"]!.GetValue<int>() > 0);
        Assert.Equal(tasks, h.Player.Tasks.OrderBy(k => k.Key).ToArray());
        Assert.Equal(items, h.Player.Items.Select(i => (i.Guid, i.Count)).ToArray());
    }
}
