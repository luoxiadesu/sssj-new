using System.Text.Json;
using System.Text.Json.Nodes;
using SssjServer.Game.Handlers;
using Xunit;

namespace SssjServer.Game.Tests;

public class CafeRandomEventTests
{
    private static readonly DateTimeOffset Start = new(2026,11,2,12,58,0,TimeSpan.FromHours(8));
    private static void Time(FeatureHarness h, DateTimeOffset t)
    {
        h.Module.FindFeature<MainCityFeature>()!.Events.Clock=()=>t;
        h.Module.FindFeature<MiscCommandsFeature>()!.Events.Clock=()=>t;
    }
    private static async Task<FeatureHarness> Harness(string id)
    {
        var h=await FeatureHarness.CreateAsync("cafe-random-"+id); Time(h,Start);
        h.Player.Extra["cafe"]=new JsonObject { ["level"]=4 };
        return h;
    }
    private static JsonObject Reply(FeatureHarness h) => JsonNode.Parse(h.LastOutbound.Json)!["tbParam"]!.AsObject();
    private static Task Query(FeatureHarness h,string type="ShangXian") => h.DispatchLuaCallAsync(170,new JsonObject {["type"]=type}.ToJsonString());
    private static Task Complete(FeatureHarness h,JsonObject ev) => h.DispatchLuaCallAsync(171,new JsonObject {["ID"]=ev["ID"]!.DeepClone(),["EventToken"]=ev["EventToken"]!.DeepClone()}.ToJsonString());
    private static string Snapshot(Player p)=>JsonSerializer.Serialize(PlayerStore.PlayerDto.FromPlayer(p),PlayerStore.JsonOptions);
    private static string FileOf(FeatureHarness h)=>Path.Combine(h.Module.Store.DirectoryPath,h.Player.Account+".player.json");

    [Theory] [InlineData(1,false)] [InlineData(3,false)] [InlineData(4,true)] [InlineData(30,true)]
    public async Task OriginalCafeLevelGate(int level,bool expected)
    {
        using var h=await Harness("gate-"+level);h.Player.Extra["cafe"]!["level"]=level;
        await Query(h);Assert.Equal(expected,Reply(h)["random_event_ID"] is JsonObject);
    }
    [Fact]
    public async Task EventIsPersistentAndQueriesNeverRerollOrGrant()
    {
        using var h=await Harness("query");int gold=h.Player.GetMoney(2);await Query(h);
        var ev=Reply(h)["random_event_ID"]!.DeepClone();string snapshot=Snapshot(h.Player);
        Assert.Equal(CafeRandomEvents.Policy,ev["localPolicy"]!.GetValue<string>());
        Assert.Equal(32,ev["EventToken"]!.GetValue<string>().Length);
        Assert.Equal("nil",ev["Plot"]!.GetValue<string>());
        Assert.Contains(ev["Type"]!.GetValue<int>(),new[]{1,2,4});
        await Query(h,"ZhengDian");Assert.True(JsonNode.DeepEquals(ev,Reply(h)["random_event_ID"]));
        Assert.Equal(snapshot,Snapshot(h.Player));Assert.Equal(gold,h.Player.GetMoney(2));
        var saved=h.Module.Store.Load(h.Player.Account)!;h.Session.Tag=saved;Time(h,Start.AddDays(4));
        await Query(h);Assert.True(JsonNode.DeepEquals(ev,Reply(h)["random_event_ID"]));
    }
    [Fact]
    public async Task CompletionGrantsOncePersistsAndLostAcknowledgmentCanRetry()
    {
        using var h=await Harness("complete");await Query(h);var ev=Reply(h)["random_event_ID"]!.AsObject();int gold=h.Player.GetMoney(2);
        await Complete(h,ev);Assert.True(Reply(h)["ret"]!.GetValue<bool>());Assert.Equal(gold+2500,h.Player.GetMoney(2));
        Assert.Equal(gold+2500,h.Module.Store.Load(h.Player.Account)!.GetMoney(2));
        Assert.Null(h.Player.Extra[CafeRandomEvents.Key]!["pending"]);string snapshot=Snapshot(h.Player);
        await Complete(h,ev);Assert.True(Reply(h)["replay"]!.GetValue<bool>());Assert.Equal(snapshot,Snapshot(h.Player));
        h.Session.Tag=h.Module.Store.Load(h.Player.Account)!;await Complete(h,ev);Assert.True(Reply(h)["ret"]!.GetValue<bool>());
        Assert.Equal(gold+2500,((Player)h.Session.Tag).GetMoney(2));
    }
    [Fact]
    public async Task CooldownUsesAbsoluteSecondsAcrossHourAndDayAndNeverAccumulatesOfflineEvents()
    {
        using var h=await Harness("cooldown");await Query(h);var old=Reply(h)["random_event_ID"]!.AsObject();await Complete(h,old);
        Time(h,Start.AddSeconds(3599));await Query(h);Assert.Null(Reply(h)["random_event_ID"]);
        Time(h,Start.AddSeconds(3600));await Query(h);var next=Reply(h)["random_event_ID"]!.DeepClone();
        Assert.NotEqual(old["EventToken"]!.GetValue<string>(),next["EventToken"]!.GetValue<string>());
        await Complete(h,old);Assert.False(Reply(h)["ret"]!.GetValue<bool>());
        Time(h,Start.AddDays(90));await Query(h);Assert.True(JsonNode.DeepEquals(next,Reply(h)["random_event_ID"]));
    }
    [Theory] [InlineData("{}")] [InlineData("[]")] [InlineData("null")]
    [InlineData("{\"ID\":1,\"EventToken\":\"fake\"}")]
    public async Task MissingOrForgedCompletionDoesNotReward(string request)
    {
        using var h=await Harness("invalid-"+request.Length);await Query(h);string before=Snapshot(h.Player);
        await h.DispatchLuaCallAsync(171,request);Assert.False(Reply(h)["ret"]!.GetValue<bool>());Assert.Equal(before,Snapshot(h.Player));
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task SaveFailureRestoresExactStateAndAllowsRetry(bool complete)
    {
        using var h=await Harness("save-"+complete);JsonObject? ev=null;if(complete){await Query(h);ev=Reply(h)["random_event_ID"]!.AsObject();}
        h.Module.Store.SaveRequired(h.Player);string before=Snapshot(h.Player);byte[] disk=File.ReadAllBytes(FileOf(h));
        var root=h.Player.Extra.GetValueOrDefault(CafeRandomEvents.Key);Directory.CreateDirectory(FileOf(h)+".tmp");
        try
        {
            if(complete)await Complete(h,ev!);else await Query(h);
            if(complete)Assert.False(Reply(h)["ret"]!.GetValue<bool>());else Assert.Null(Reply(h)["random_event_ID"]);
            Assert.Equal(before,Snapshot(h.Player));Assert.Same(root,h.Player.Extra.GetValueOrDefault(CafeRandomEvents.Key));Assert.Equal(disk,File.ReadAllBytes(FileOf(h)));
        }
        finally {Directory.Delete(FileOf(h)+".tmp");}
        if(complete){await Complete(h,ev!);Assert.True(Reply(h)["ret"]!.GetValue<bool>());}
        else {await Query(h);Assert.NotNull(Reply(h)["random_event_ID"]);}
    }
    [Fact]
    public async Task OverflowRejectsWholeCompletionWithoutConsumingEvent()
    {
        using var h=await Harness("overflow");await Query(h);var ev=Reply(h)["random_event_ID"]!.AsObject();h.Player.Money[2]=int.MaxValue-2499;
        string before=Snapshot(h.Player);await Complete(h,ev);Assert.False(Reply(h)["ret"]!.GetValue<bool>());Assert.Equal(before,Snapshot(h.Player));
    }
    [Fact]
    public async Task ConcurrentCompletionGrantsOnce()
    {
        using var h=await Harness("concurrent");await Query(h);var ev=Reply(h)["random_event_ID"]!.AsObject();int gold=h.Player.GetMoney(2);
        await Task.WhenAll(Enumerable.Range(0,10).Select(_=>Task.Run(()=>Complete(h,ev))));Assert.Equal(gold+2500,h.Player.GetMoney(2));
    }
    [Fact]
    public async Task RealCompletionAdvancesOriginalAchievementOnceWithoutResettingClaimedBit()
    {
        using var h=await Harness("achievement");h.Player.SetTask(6,2213,MissionFeature.ComposeTaskValue(12,1));
        await Query(h);var ev=Reply(h)["random_event_ID"]!.AsObject();await Complete(h,ev);
        Assert.Equal(MissionFeature.ComposeTaskValue(13,1),h.Player.GetTask(6,2213));
        await Complete(h,ev);Assert.Equal(MissionFeature.ComposeTaskValue(13,1),h.Player.GetTask(6,2213));
    }
    [Theory] [InlineData("fake")] [InlineData("")]
    public async Task UnknownQueryDoesNotCreateState(string type)
    {
        using var h=await Harness("unknown-"+type);string before=Snapshot(h.Player);await Query(h,type);
        Assert.Null(Reply(h)["random_event_ID"]);Assert.Equal(before,Snapshot(h.Player));
    }
}
