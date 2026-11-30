using System.Text.Json;
using System.Text.Json.Nodes;
using SssjServer.Game.Config;
using SssjServer.Game.Handlers;
using Xunit;
namespace SssjServer.Game.Tests;

public class LocalPurchaseTests
{
    static LocalPurchaseService Service(FeatureHarness h)=>h.Module.FindFeature<IbShopFeature>()!.Local;
    static JsonObject Reply(FeatureHarness h)=>JsonNode.Parse(h.LastOutbound.Json)!["tbParam"]!.AsObject();
    static Task Buy(FeatureHarness h,int type,int id,string nonce="local-test-nonce",int bp=0)=>h.DispatchLuaCallAsync(10000,new JsonObject{["Type"]=type,["Id"]=id,["BPID"]=bp,["LocalPurchaseToken"]=nonce}.ToJsonString());
    static string Snapshot(Player p)=>JsonSerializer.Serialize(PlayerStore.PlayerDto.FromPlayer(p),PlayerStore.JsonOptions);
    static string FileOf(FeatureHarness h)=>Path.Combine(h.Module.Store.DirectoryPath,h.Player.Account+".player.json");
    [Fact] public async Task Recharge_FirstBonus_NormalBonus_Retry_AndRestart(){
        using var h=await FeatureHarness.CreateAsync("local-iap-recharge");var p=h.Player;int paid=p.GetMoney(12),free=p.GetMoney(3);
        await Buy(h,2,3);Assert.Equal(0,Reply(h)["Error"]!.GetValue<int>());Assert.Equal(paid+300,p.GetMoney(12));Assert.Equal(free+300,p.GetMoney(3));Assert.Equal(1,p.GetTask(42,3));
        var snapshot=Snapshot(p);await Buy(h,2,3);Assert.Equal(snapshot,Snapshot(p));
        await Buy(h,2,3,"local-test-second");Assert.Equal(paid+600,p.GetMoney(12));Assert.Equal(free+330,p.GetMoney(3));Assert.Equal(2,p.GetTask(42,3));
        var disk=JsonNode.Parse(File.ReadAllText(FileOf(h)))!;Assert.Equal(2,disk["Tasks"]![Player.ComposeTaskId(42,3).ToString()]!.GetValue<int>());
        Assert.NotNull(disk["Extra"]![LocalPurchaseService.Key]);Assert.DoesNotContain("TradeNo",Reply(h).ToJsonString());
        await Buy(h,2,4,"local-test-nonce");Assert.Equal(20074,Reply(h)["Error"]!.GetValue<int>());Assert.Equal(0,p.GetTask(42,4));
    }
    [Fact] public async Task MonthlyCard_ExtendsDuration_PreservesDailyClaim(){
        using var h=await FeatureHarness.CreateAsync("local-iap-month");var now=new DateTimeOffset(2026,11,3,12,0,0,TimeSpan.Zero);Service(h).Clock=()=>now;
        h.Player.SetTask(1,37,12345);await Buy(h,2,1);Assert.Equal(now.AddDays(30).ToUnixTimeSeconds(),h.Player.GetTask(1,36));Assert.Equal(12345,h.Player.GetTask(1,37));
        await Buy(h,2,1,"local-test-second");Assert.Equal(now.AddDays(60).ToUnixTimeSeconds(),h.Player.GetTask(1,36));Assert.Equal(12345,h.Player.GetTask(1,37));
    }
    [Fact] public async Task ExpiredGoodsAndSaveFailure_DoNotPartiallyGrant(){
        using var h=await FeatureHarness.CreateAsync("local-iap-rollback");var service=Service(h);var table=IbShopTable.Load(TestPaths.SettingDir);
        var expired=table.All.First(x=>x.IsRealMoney&&x.EndTime>0);service.Clock=()=>DateTimeOffset.FromUnixTimeSeconds(expired.EndTime+1);h.Player.Level=300;
        var old=Snapshot(h.Player);await Buy(h,1,expired.Id);Assert.Equal(20078,Reply(h)["Error"]!.GetValue<int>());Assert.Equal(old,Snapshot(h.Player));
        h.Module.Store.SaveRequired(h.Player);var disk=File.ReadAllBytes(FileOf(h));Directory.CreateDirectory(FileOf(h)+".tmp");
        try{await Buy(h,2,3,"local-rollback-nonce");Assert.NotEqual(0,Reply(h)["Error"]!.GetValue<int>());Assert.Equal(old,Snapshot(h.Player));Assert.Equal(disk,File.ReadAllBytes(FileOf(h)));}
        finally{Directory.Delete(FileOf(h)+".tmp");}
    }
    [Fact] public async Task LifetimeLimit_AndWeeklyReset_ArePreserved(){
        using var h=await FeatureHarness.CreateAsync("local-iap-limit");var table=IbShopTable.Load(TestPaths.SettingDir);var service=Service(h);h.Player.Level=300;
        foreach(int kind in new[]{4,2,3}){
            var g=table.All.First(x=>x.IsRealMoney&&x.LimitType==kind&&x.EndTime==0);var now=DateTimeOffset.UtcNow;service.Clock=()=>now;
            h.Player.SetTask(42,10000+g.Id,g.LimitTimes-1);await Buy(h,1,g.Id,"local-limit-"+kind);Assert.Equal(0,Reply(h)["Error"]!.GetValue<int>());Assert.Equal(g.LimitTimes,h.Player.GetTask(42,10000+g.Id));
            await Buy(h,1,g.Id,"local-extra-"+kind);Assert.Equal(20075,Reply(h)["Error"]!.GetValue<int>());
            service.Clock=()=>now.AddDays(40);service.Refresh(null,h.Player);Assert.Equal(kind==4?g.LimitTimes:0,h.Player.GetTask(42,10000+g.Id));
        }
    }
    [Fact] public async Task EveryConfiguredPaidGift_FulfilsItsOriginalReward(){
        var table=IbShopTable.Load(TestPaths.SettingDir);int tested=0;
        foreach(var g in table.All.Where(x=>x.IsRealMoney)){
            using var h=await FeatureHarness.CreateAsync("iap-catalog-"+g.Id);h.Player.Level=300;
            long when=g.StartTime>0?g.StartTime+1:g.EndTime>0?g.EndTime-1:DateTimeOffset.UtcNow.ToUnixTimeSeconds();Service(h).Clock=()=>DateTimeOffset.FromUnixTimeSeconds(when);
            await Buy(h,1,g.Id,"catalog-nonce-"+g.Id);Assert.True(Reply(h)["Error"]!.GetValue<int>()==0,"Gift "+g.Id+": "+Reply(h));Assert.Equal(1,h.Player.GetTask(42,10000+g.Id));tested++;
        }Assert.Equal(299,tested);
    }
    [Fact] public async Task CycleMail_IsOncePerDueDay_AndPersisted(){
        using var h=await FeatureHarness.CreateAsync("local-iap-cycle");var service=Service(h);var cycle=service.Catalog.Cycles.First(x=>x.Day==0);var table=IbShopTable.Load(TestPaths.SettingDir);
        var g=table.All.First(x=>x.IsRealMoney&&x.Gdpl!.Take(4).SequenceEqual(cycle.Gift));var now=DateTimeOffset.FromUnixTimeSeconds(g.StartTime>0?g.StartTime+1:DateTimeOffset.UtcNow.ToUnixTimeSeconds());service.Clock=()=>now;h.Player.Level=300;
        await Buy(h,1,g.Id);Assert.Equal(0,Reply(h)["Error"]!.GetValue<int>());var before=MailFeature.Load(h.Player).Count;
        service.Clock=()=>now.AddDays(3);service.Refresh(null,h.Player);var added=MailFeature.Load(h.Player).Count-before;Assert.Equal(service.Catalog.Cycles.Count(x=>x.Id==cycle.Id&&x.Day is >0 and <=3),added);
        var snapshot=Snapshot(h.Player);service.Refresh(null,h.Player);Assert.Equal(snapshot,Snapshot(h.Player));Assert.NotNull(h.Module.Store.Load(h.Player.Account)!.Extra[LocalPurchaseService.Key]);
    }
    [Fact] public async Task BattlePass_LimitIsScopedToSeason_AndInactiveSeasonRejected(){
        using var h=await FeatureHarness.CreateAsync("local-iap-pass");var service=Service(h);h.Player.Level=300;
        foreach(var bp in service.Catalog.Passes.Select(x=>x.BpId).Distinct().OrderBy(x=>x).Take(2)){
            var product=service.Catalog.Passes.First(x=>x.BpId==bp&&x.BpType==0);service.Clock=()=>DateTimeOffset.FromUnixTimeSeconds(service.Catalog.PassTimes[bp].Start+1);
            await Buy(h,2,product.Id,"pass-first-"+bp,bp);Assert.Equal(0,Reply(h)["Error"]!.GetValue<int>());Assert.Equal(bp,h.Player.GetTask(66,1));
            await Buy(h,2,product.Id,"pass-again-"+bp,bp);Assert.Equal(20075,Reply(h)["Error"]!.GetValue<int>());
        }
        service.Clock=()=>DateTimeOffset.UtcNow;await Buy(h,2,9000,"pass-expired-1",4);Assert.Equal(20078,Reply(h)["Error"]!.GetValue<int>());
    }
}
