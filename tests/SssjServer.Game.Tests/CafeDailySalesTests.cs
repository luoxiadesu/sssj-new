using System.Text.Json;
using System.Text.Json.Nodes;
using SssjServer.Game.Config;
using SssjServer.Game.Handlers;
using Xunit;

namespace SssjServer.Game.Tests;

public class CafeDailySalesTests
{
    private const int Day = 20755;
    private static int Amount(Player p, int guest, int slot) => p.GetTask(23, guest * 10 + slot) / 1000;
    private static void Sale(Player p, int guest, int[] gains, int day = Day)
    {
        Assert.True(CafeDailySales.TryPlan(p, [201, 202], day, guest, gains, out var update));
        CafeDailySales.Apply(p, update);
    }

    [Fact]
    public void ActualClientDecimalFormatAndPerGuestTotalsMatchCreditedAmounts()
    {
        var p = new Player("sales-format", 1);
        Sale(p, 201, [15, 1, 1]);
        Sale(p, 202, [7, 0, 0]);
        Sale(p, 201, [5, 2, 3]);
        Assert.Equal(20755, p.GetTask(23, 2010));
        Assert.Equal(3755, p.GetTask(23, 2011));
        Assert.Equal(4755, p.GetTask(23, 2012));
        Assert.Equal(7755, p.GetTask(23, 2020));
        Assert.Equal(755, p.GetTask(23, 2021));
        Assert.Equal(755, p.GetTask(23, 2022));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    [InlineData(2000)]
    public void FullDayRolloverClearsEveryGuestEvenWhenClientDayTagRepeats(int days)
    {
        var p = new Player("sales-rollover", 1);
        Sale(p, 201, [15, 1, 1]);
        Sale(p, 202, [7, 0, 0], Day + days);
        Assert.Equal(0, Amount(p, 201, 0));
        Assert.Equal(7, Amount(p, 202, 0));
        Assert.Equal((Day + days) % 1000, p.GetTask(23, 2010) % 1000);
    }

    [Fact]
    public void PlanningHasNoSideEffectsAndApplyingPreservesOtherTasksMoneyAndExtra()
    {
        var p = new Player("sales-pure", 1);
        p.SetTask(23, 1, 256); p.SetTask(1, 32, 30); p.SetMoney(2, 999);
        p.Extra["cafeDailyEarnings"] = new JsonObject { ["day"] = Day, ["gold"] = 123, ["coin"] = 3 };
        string before = JsonSerializer.Serialize(p);
        Assert.True(CafeDailySales.TryPlan(p, [201, 202], Day, 201, [7, 0, 0], out var plan));
        Assert.Equal(before, JsonSerializer.Serialize(p));
        CafeDailySales.Apply(p, plan);
        Assert.Equal(256, p.GetTask(23, 1)); Assert.Equal(30, p.GetTask(1, 32)); Assert.Equal(999, p.GetMoney(2));
        Assert.Equal(123, p.Extra["cafeDailyEarnings"]!["gold"]!.GetValue<int>());
        Assert.Equal(3, p.Extra["cafeDailyEarnings"]!["coin"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(-1, 201, 0)]
    [InlineData(Day, 999, 0)]
    [InlineData(Day, 201, -1)]
    [InlineData(Day, 201, int.MaxValue)]
    public void InvalidOrUnrepresentableSalesDoNotMutateAnything(int day, int guest, int gold)
    {
        var p = new Player("sales-invalid", 1);
        Sale(p, 201, [15, 1, 1]);
        string before = JsonSerializer.Serialize(p);
        Assert.False(CafeDailySales.TryPlan(p, [201, 202], day, guest, [gold, 0, 0], out _));
        Assert.Equal(before, JsonSerializer.Serialize(p));
    }

    [Fact]
    public void EncodedCounterChecksFinalDaySuffixAtInt32Boundary()
    {
        var p = new Player("sales-boundary", 1);
        int max = (int.MaxValue - Day % 1000) / 1000;
        Sale(p, 201, [max, 0, 0]);
        string before = JsonSerializer.Serialize(p);
        Assert.False(CafeDailySales.TryPlan(p, [201, 202], Day, 201, [1, 0, 0], out _));
        Assert.Equal(before, JsonSerializer.Serialize(p));
    }

    [Theory]
    [InlineData(201, 0, 0, 0)]
    [InlineData(201, 15, 1, 1)]
    [InlineData(202, 7, 0, 0)]
    public async Task PersistedCountersSurviveReloadAndPrepareDoesNotResetCurrentDay(int guest, int gold, int coin, int hot)
    {
        using var h = await FeatureHarness.CreateAsync("sales-persist");
        int day = CafeFeature.CafeDayIndex(DateTimeOffset.UtcNow);
        Assert.True(CafeDailySales.TryPlan(h.Player, CafeTable.Load(TestPaths.SettingDir).Guests.Keys,
            day, guest, [gold, coin, hot], out var plan));
        CafeDailySales.Apply(h.Player, plan); h.Module.Store.Save(h.Player);
        h.RunPrepareHooks();
        Assert.Equal(gold, Amount(h.Player, guest, 0));
        var loaded = h.Module.Store.Load(h.Player.Account)!;
        Assert.Equal(gold, Amount(loaded, guest, 0));
        Assert.Equal(coin, Amount(loaded, guest, 1));
        Assert.Equal(hot, Amount(loaded, guest, 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlineAndElapsedSettlementUpdateStatsExactlyOnce(bool elapsed)
    {
        using var h = await Seated();
        int before = h.Player.GetMoney(2);
        if (elapsed) await h.DispatchLuaCallAsync(CafeFeature.ReqCafeDataCmd, "[]");
        else await h.DispatchLuaCallAsync(CafeBizFeature.DrinkOffCoffeeCmd, "{\"customeridx\":7}");
        int gain = h.Player.GetMoney(2) - before;
        Assert.True(gain > 0);
        Assert.Equal(gain, Amount(h.Player, 201, 0));
        Assert.True(await h.WaitForPfAsync(GamePf.TaskValueSyncRsp));
        string ledger = h.Player.Extra[CafeDailySales.ExtraKey]!.ToJsonString();
        await h.DispatchLuaCallAsync(CafeBizFeature.DrinkOffCoffeeCmd, "{\"customeridx\":7}");
        Assert.Equal(ledger, h.Player.Extra[CafeDailySales.ExtraKey]!.ToJsonString());
        Assert.Equal(before + gain, h.Player.GetMoney(2));
        Assert.Equal(gain, Amount(h.Module.Store.Load(h.Player.Account)!, 201, 0));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public async Task StatisticsCountClippedPayoutNotNominalCoffeeRewards(int remaining, bool walletAlreadyOverCap)
    {
        using var h = await Seated();
        int day = CafeFeature.CafeDayIndex(DateTimeOffset.UtcNow);
        int goldLimit = CafeTable.Load(TestPaths.SettingDir).LevelRowFor(5)!.DailyLmtGold;
        h.Player.Extra["cafeDailyEarnings"] = new JsonObject { ["day"] = day, ["gold"] = goldLimit - remaining, ["coin"] = 0 };
        if (walletAlreadyOverCap) h.Player.SetMoney(7, 99_719_185);
        int before = h.Player.GetMoney(2), coin = h.Player.GetMoney(7);
        await h.DispatchLuaCallAsync(CafeBizFeature.DrinkOffCoffeeCmd, "{\"customeridx\":7}");
        Assert.Equal(remaining, h.Player.GetMoney(2) - before);
        Assert.Equal(remaining, Amount(h.Player, 201, 0));
        Assert.Equal(h.Player.GetMoney(7) - coin, Amount(h.Player, 201, 1));
        if (walletAlreadyOverCap) Assert.Equal(0, Amount(h.Player, 201, 1));
    }

    [Fact]
    public async Task RolloverOnPrepareClearsDisplayedTotalsWithoutChangingWalletOrPayoutLimits()
    {
        using var h = await FeatureHarness.CreateAsync("sales-prepare");
        Sale(h.Player, 201, [15, 1, 1], CafeFeature.CafeDayIndex(DateTimeOffset.UtcNow) - 1000);
        int gold = h.Player.GetMoney(2);
        h.RunPrepareHooks();
        Assert.Equal(0, Amount(h.Player, 201, 0));
        Assert.Equal(gold, h.Player.GetMoney(2));
    }

    private static async Task<FeatureHarness> Seated()
    {
        var h = await FeatureHarness.CreateAsync("sales-settlement");
        h.Player.Level = 300;
        CafeFeature.WriteState(h.Player, new CafeFeature.CafeState(5, 1000, 0));
        await h.DispatchLuaCallAsync(CafeBizFeature.UpdateSeatListCmd,
            "{\"seatlist\":[{\"position\":1,\"customeridx\":7,\"customertype\":201,\"coffeetype\":1,\"starttime\":1}]}");
        return h;
    }
}
