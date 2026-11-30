using System.Text.Json;
using System.Text.Json.Nodes;
using SssjServer.Game.Config;
using SssjServer.Game.Handlers;
using Xunit;

namespace SssjServer.Game.Tests;

public class ActivityHubFeatureTests
{
    private static readonly DateTimeOffset Noon=new(2026,10,30,12,0,0,TimeSpan.FromHours(8));
    private static void Time(FeatureHarness h,DateTimeOffset now)
    {
        h.Module.FindFeature<ActivityHubFeature>()!.Clock=()=>now;
        h.Module.FindFeature<SignUpFeature>()!.Clock=()=>now;
        h.Module.FindFeature<EnergyGetFeature>()!.Clock=()=>now;
    }
    private static async Task<FeatureHarness> Harness(string id)
    {var h=await FeatureHarness.CreateAsync("activity-hub-"+id);Time(h,Noon);h.Player.RegisterTime=(ulong)Noon.AddDays(-7).ToUnixTimeSeconds();return h;}
    private static string Snapshot(Player p)=>JsonSerializer.Serialize(PlayerStore.PlayerDto.FromPlayer(p),PlayerStore.JsonOptions);
    private static string PathOf(FeatureHarness h)=>Path.Combine(h.Module.Store.DirectoryPath,h.Player.Account+".player.json");
    private static JsonObject Reply(FeatureHarness h)
    {var n=JsonNode.Parse(h.LastOutbound.Json)!;return (n["tbParam"]??n).AsObject();}
    private static Task Buy(FeatureHarness h)=>h.DispatchLuaCallAsync(387,"{\"nId\":149}");
    private static Task Recruit(FeatureHarness h,int day)=>h.DispatchLuaCallAsync(386,new JsonObject {["nId"]=149,["nIdx"]=day}.ToJsonString());
    private static Task Festival(FeatureHarness h,int id)=>h.DispatchFunctionAsync("HalfYearFestivalGetAward",new JsonObject {["AwardId"]=id}.ToJsonString());
    private static Task Matrix(FeatureHarness h,int row)=>h.DispatchFunctionAsync("NormalActivityGetAward",new JsonObject {["nActivityId"]=20,["nIndex"]=row}.ToJsonString());
    private static Task Cell(FeatureHarness h,int id)=>h.DispatchFunctionAsync("NormalActivityGetAward",new JsonObject {["nActivityId"]=20,["bClickTarget"]=true,["nId"]=id}.ToJsonString());
    private static void MatrixReady(FeatureHarness h,bool clicked)
    {
        var table=ActivityHubTable.Load(TestPaths.SettingDir);var missions=MissionTable.Load(TestPaths.SettingDir);
        int index=0;foreach(int id in table.Matrices[0].Missions)
        {h.Player.SetTask(18,id,MissionFeature.ComposeTaskValue(missions.GetAchieveOther(id)!.RequiredCount(true),0));h.Player.SetTask(27,201+index++,clicked?1:0);}
    }

    [Fact]
    public void RealConfigurationContainsTheFifteenEscortDaysSevenMatrixRewardsAndSevenFestivalTiers()
    {
        var table=ActivityHubTable.Load(TestPaths.SettingDir);Assert.Equal(15,table.RecruitDays.Count);Assert.Equal(7,table.Matrices.Count);Assert.Equal(7,table.Festivals.Count);
        Assert.Equal(new[] {97,94,95,99,93,98,96,101,100},table.Matrices[0].Missions);
        Assert.Equal(500,table.Festivals[5].Days);Assert.Contains(table.RecruitDays[15].Awards,a=>a[0]==15 && a[1]==1 && a[4]==100000);
    }
    [Fact]
    public async Task EscortActivationIsFreePersistentAndIdempotentWithoutGrantingUnelapsedDays()
    {
        using var h=await Harness("buy");var money=new Dictionary<int,int>(h.Player.Money);
        await Buy(h);Assert.False(Reply(h).ContainsKey("nError"));Assert.True(Reply(h)["localPurchase"]!.GetValue<bool>());
        Assert.Equal(1,h.Player.GetTask(73,600));Assert.Equal(1,h.Player.GetTask(73,700)&3);Assert.Equal(0,(h.Player.GetTask(73,700)>>2)&3);
        Assert.Equal(money.OrderBy(x=>x.Key),h.Player.Money.OrderBy(x=>x.Key));Assert.Equal(1,h.Module.Store.Load(h.Player.Account)!.GetTask(73,600));
        string first=Snapshot(h.Player);await Buy(h);Assert.Equal(first,Snapshot(h.Player));
        await Recruit(h,2);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());
        await Recruit(h,1);Assert.False(Reply(h).ContainsKey("nError"));Assert.Equal(2,h.Player.GetTask(73,700)&3);Assert.NotEmpty(Reply(h)["tbAward"]!.AsArray());
        string claimed=Snapshot(h.Player);await Recruit(h,1);Assert.Equal(claimed,Snapshot(h.Player));Assert.Empty(Reply(h)["tbAward"]!.AsArray());
    }
    [Fact]
    public async Task EscortCountsDistinctLoginDaysNotOfflineCalendarDaysAndSurvivesReload()
    {
        using var h=await Harness("login-days");await Buy(h);
        var hub=h.Module.FindFeature<ActivityHubFeature>()!;
        hub.OnPlayerPulse(h.Session,h.Player);Assert.Equal(1,h.Player.Extra[ActivityHubFeature.Key]!["escortLogins"]!.GetValue<int>());
        Time(h,Noon.AddDays(5));hub.OnPlayerPulse(h.Session,h.Player);Assert.Equal(2,h.Player.Extra[ActivityHubFeature.Key]!["escortLogins"]!.GetValue<int>());
        Assert.Equal(1,(h.Player.GetTask(73,700)>>2)&3);Assert.Equal(0,(h.Player.GetTask(73,700)>>4)&3);
        var saved=h.Module.Store.Load(h.Player.Account)!;h.Session.Tag=saved;
        await h.DispatchLuaCallAsync(386,"{\"nId\":149,\"nIdx\":2}");Assert.False(Reply(h).ContainsKey("nError"));Assert.Equal(2,(saved.GetTask(73,700)>>2)&3);
    }
    [Fact]
    public async Task ExistingEscortFlagsAndHistoricalLoginCountArePreserved()
    {
        using var h=await Harness("existing");h.Player.SetTask(1,2001,6767);h.Player.SetTask(73,600,1);h.Player.SetTask(73,700,2|(2<<8));
        h.Module.FindFeature<ActivityHubFeature>()!.OnPlayerPulse(h.Session,h.Player);
        Assert.Equal(6767,h.Player.GetTask(1,2001));Assert.Equal(2,h.Player.GetTask(73,700)&3);Assert.Equal(2,(h.Player.GetTask(73,700)>>8)&3);
        Assert.Equal(5,h.Player.Extra[ActivityHubFeature.Key]!["escortLogins"]!.GetValue<int>());
    }
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)] [InlineData(7)]
    public async Task EveryFestivalTierGrantsOnceAndReplaysWithoutRewards(int id)
    {
        using var h=await Harness("festival-"+id);h.Player.Level=30;h.Player.SetTask(1,2001,6767);
        await Festival(h,id);Assert.False(Reply(h).ContainsKey("nError"));Assert.Equal(1,h.Player.GetTask(67,id));Assert.NotEmpty(Reply(h)["tbAward"]!.AsArray());
        string after=Snapshot(h.Player);await Festival(h,id);Assert.Equal(after,Snapshot(h.Player));Assert.Empty(Reply(h)["AwardId"]!.AsArray());
    }
    [Fact]
    public async Task FestivalRequiresBothActualLoginProgressAndLevel()
    {
        using var h=await Harness("festival-gate");h.Player.Level=30;h.Player.SetTask(1,2001,49);await Festival(h,1);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());
        h.Player.SetTask(1,2001,50);h.Player.Level=29;await Festival(h,1);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());Assert.Equal(0,h.Player.GetTask(67,1));
    }
    [Fact]
    public async Task MatrixCellsRowsColumnsAndAllRewardAreIndependentAndIdempotent()
    {
        using var h=await Harness("matrix-all");MatrixReady(h,false);
        await Matrix(h,0);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());
        foreach(int id in ActivityHubTable.Load(TestPaths.SettingDir).Matrices[0].Missions)
        {await Cell(h,id);Assert.False(Reply(h).ContainsKey("nError"));}
        for(int row=0;row<=6;row++)
        {
            await Matrix(h,row);Assert.False(Reply(h).ContainsKey("nError"));Assert.Equal(1,h.Player.GetTask(25,200+row));Assert.NotEmpty(Reply(h)["tbReward"]!.AsArray());
            string claimed=Snapshot(h.Player);await Matrix(h,row);Assert.Equal(claimed,Snapshot(h.Player));Assert.Empty(Reply(h)["tbReward"]!.AsArray());
        }
        Assert.Contains(h.Player.Items,i=>i.Genre==1 && i.Detail==6 && i.Particular==1 && i.Level==3);
    }
    [Fact]
    public async Task MatrixRejectsForgedCellAndCannotTreatAnUnlockedButIncompleteTaskAsFinished()
    {
        using var h=await Harness("matrix-invalid");h.Player.SetTask(27,201,1);
        await Matrix(h,1);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());Assert.Equal(0,h.Player.GetTask(25,201));
        await Cell(h,987654);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());
        await Cell(h,97);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());
    }
    [Theory]
    [InlineData("buy")] [InlineData("escort")] [InlineData("matrix")] [InlineData("festival")]
    [InlineData("sign")] [InlineData("energy")] [InlineData("month")]
    public async Task FailedPersistenceRestoresTasksRewardsMoneyGirlIdentityAndGuidAllocation(string operation)
    {
        using var h=await Harness("rollback-"+operation);h.Player.Level=30;h.Player.SetTask(1,2001,500);
        if(operation=="escort")await Buy(h);
        if(operation=="matrix")MatrixReady(h,true);
        if(operation=="month"){h.Player.SetTask(1,36,(int)Noon.AddDays(2).ToUnixTimeSeconds());h.Player.SetTask(20,11001,1);}
        h.Player.Extra["signup"]=new JsonObject {["month"]=10,["day"]=30,["year"]=2026};
        var node=h.Player.Extra["signup"];var items=h.Player.Items.ToArray();var girls=h.Player.Girls.ToArray();string before=Snapshot(h.Player);
        h.Module.Store.SaveRequired(h.Player);byte[] disk=File.ReadAllBytes(PathOf(h));Directory.CreateDirectory(PathOf(h)+".tmp");
        try
        {
            switch(operation)
            {
                case "buy":await Buy(h);break;case "escort":await Recruit(h,1);break;case "matrix":await Matrix(h,0);break;case "festival":await Festival(h,5);break;
                case "sign":case "month":await h.DispatchFunctionAsync("SignUpMsg","{\"nType\":1}");break;
                case "energy":await h.DispatchFunctionAsync("NormalActivityGetAward","{\"nActivityId\":8}");break;
            }
            Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());Assert.Equal(before,Snapshot(h.Player));Assert.Same(node,h.Player.Extra["signup"]);
            Assert.Equal(items,h.Player.Items);Assert.Equal(girls,h.Player.Girls);Assert.Equal(disk,File.ReadAllBytes(PathOf(h)));
        }
        finally{Directory.Delete(PathOf(h)+".tmp");}
    }
    [Fact]
    public async Task DailySignAndEnergyUseBeijingTimeAndPersistBeforeSuccess()
    {
        using var h=await Harness("sign-energy");h.Player.SetMoney(1,500);await h.DispatchFunctionAsync("SignUpMsg","{\"nType\":1}");Assert.True(Reply(h)["bSuccess"]!.GetValue<bool>());
        await h.DispatchFunctionAsync("NormalActivityGetAward","{\"nActivityId\":8}");Assert.Equal(30,Reply(h)["nEnergy"]!.GetValue<int>());Assert.Equal(530,h.Player.Vigour);
        await h.DispatchFunctionAsync("NormalActivityGetAward","{\"nActivityId\":8}");Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());Assert.Equal(530,h.Player.Vigour);
        Time(h,Noon.AddHours(6));await h.DispatchFunctionAsync("NormalActivityGetAward","{\"nActivityId\":8}");Assert.Equal(560,h.Player.Vigour);
        Assert.Equal(560,h.Module.Store.Load(h.Player.Account)!.Vigour);
        Time(h,Noon.AddDays(1).AddHours(-8));await h.DispatchFunctionAsync("SignUpMsg","{\"nType\":1}");Assert.True(Reply(h)["bSuccess"]!.GetValue<bool>());Assert.Equal(2,h.Player.GetTask(20,11002));
    }
    [Fact]
    public async Task ActiveMonthlyCardBenefitsAreGrantedOnceEvenWhenNormalSignAlreadyCompleted()
    {
        using var h=await Harness("month");h.Player.SetTask(1,36,(int)Noon.AddDays(2).ToUnixTimeSeconds());h.Player.SetMoney(1,100);int gems=h.Player.GetMoney(3);
        await h.DispatchFunctionAsync("SignUpMsg","{\"nType\":1}");Assert.Equal(1,h.Player.GetTask(20,11004));Assert.Equal(1,h.Player.GetTask(20,11005));Assert.Equal(130,h.Player.Vigour);Assert.Equal(gems+50,h.Player.GetMoney(3));
        string before=Snapshot(h.Player);await h.DispatchFunctionAsync("SignUpMsg","{\"nType\":1}");Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());Assert.Equal(before,Snapshot(h.Player));
        h.Player.SetTask(20,11005,0);await h.DispatchFunctionAsync("SignUpMsg","{\"nType\":1}");Assert.True(Reply(h)["bSuccess"]!.GetValue<bool>());Assert.Equal(160,h.Player.Vigour);Assert.Equal(gems+50,h.Player.GetMoney(3));Assert.Equal(1,h.Player.GetTask(20,11002));
    }
    [Fact]
    public async Task SameMonthAndDayInAnotherYearStillResetsTheDailyAndMonthlyFlags()
    {
        using var h=await Harness("year");h.Player.Extra["signup"]=new JsonObject {["year"]=2025,["month"]=10,["day"]=30};h.Player.SetTask(20,11001,1);h.Player.SetTask(20,11002,25);
        h.Player.Extra["energyget"]=new JsonObject {["year"]=2025,["month"]=10,["day"]=30};h.Player.SetTask(20,10001,1);
        await h.DispatchFunctionAsync("SignUpMsg","{\"nType\":1}");Assert.True(Reply(h)["bSuccess"]!.GetValue<bool>());Assert.Equal(1,h.Player.GetTask(20,11002));
        await h.DispatchFunctionAsync("NormalActivityGetAward","{\"nActivityId\":8}");Assert.False(Reply(h).ContainsKey("nError"));Assert.Equal(2026,h.Player.Extra["energyget"]!["year"]!.GetValue<int>());
    }
    [Theory]
    [InlineData("sign")] [InlineData("festival")] [InlineData("energy")]
    public async Task CurrencyOverflowRejectsTheWholeRewardAndKeepsClaimAvailable(string operation)
    {
        using var h=await Harness("overflow-"+operation);h.Player.Level=30;h.Player.SetTask(1,2001,1000);
        int currency=operation=="sign"?2:operation=="festival"?3:1;h.Player.SetMoney(currency,int.MaxValue);
        string before=Snapshot(h.Player);
        if(operation=="sign")await h.DispatchFunctionAsync("SignUpMsg","{\"nType\":1}");
        else if(operation=="festival")await Festival(h,1);else await h.DispatchFunctionAsync("NormalActivityGetAward","{\"nActivityId\":8}");
        Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());Assert.Equal(before,Snapshot(h.Player));
    }
    [Fact]
    public async Task ResignCannotChargeForAnAlreadyFilledCalendar()
    {
        using var h=await Harness("resign-full");h.Player.Extra["signup"]=new JsonObject {["year"]=2026,["month"]=10,["day"]=30};
        h.Player.SetTask(20,11001,1);h.Player.SetTask(20,11002,30);int before=h.Player.GetMoney(3);
        await h.DispatchFunctionAsync("SignUpMsg","{\"nType\":2}");Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());Assert.Equal(before,h.Player.GetMoney(3));Assert.Equal(30,h.Player.GetTask(20,11002));
    }
    [Theory]
    [InlineData("[]")] [InlineData("null")] [InlineData("{\"nId\":999}")]
    public async Task InvalidPurchaseNeverActivatesAnUnknownPlan(string parameter)
    {using var h=await Harness("invalid-"+parameter.Length);await h.DispatchLuaCallAsync(387,parameter);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());Assert.Equal(0,h.Player.GetTask(73,600));}

    [Fact]
    public async Task OptionalCopiedSavePreviewExercisesTheVisibleActivitiesWithoutChangingTheSource()
    {
        string? source=Environment.GetEnvironmentVariable("SSSJ_ACTIVITY_SAVE_PREVIEW");if(string.IsNullOrEmpty(source))return;
        byte[] original=File.ReadAllBytes(source);
        var copy=JsonSerializer.Deserialize<PlayerStore.PlayerDto>(original,PlayerStore.JsonOptions)!.ToPlayer();
        using var h=await Harness("copied-save");h.Session.Tag=copy;
        int historicalLogins=copy.GetTask(1,2001);var identities=new {copy.Account,copy.Roleid,copy.Level,copy.Exp,copy.RegisterTime};
        await Buy(h);Assert.False(Reply(h).ContainsKey("nError"));await Recruit(h,1);Assert.False(Reply(h).ContainsKey("nError"));
        foreach(int id in ActivityHubTable.Load(TestPaths.SettingDir).Matrices[0].Missions)
        {await Cell(h,id);Assert.False(Reply(h).ContainsKey("nError"));}
        for(int row=0;row<=6;row++){await Matrix(h,row);Assert.False(Reply(h).ContainsKey("nError"));}
        for(int tier=1;tier<=7;tier++){await Festival(h,tier);Assert.False(Reply(h).ContainsKey("nError"));}
        await h.DispatchFunctionAsync("SignUpMsg","{\"nType\":1}");bool alreadySigned=Reply(h).ContainsKey("nError");
        await h.DispatchFunctionAsync("NormalActivityGetAward","{\"nActivityId\":8}");bool alreadyHadEnergy=Reply(h).ContainsKey("nError");
        Assert.Equal(identities,new {copy.Account,copy.Roleid,copy.Level,copy.Exp,copy.RegisterTime});Assert.Equal(historicalLogins,copy.GetTask(1,2001));
        Assert.Equal(original,File.ReadAllBytes(source));
        File.WriteAllText(source+".preview.json",JsonSerializer.Serialize(new {status="passed",escortActivatedAndFirstDayClaimed=true,matrixRewardGroups=7,festivalTiers=7,
            dailySignAlreadyClaimed=alreadySigned,noonEnergyAlreadyClaimed=alreadyHadEnergy,historicalLoginCountPreserved=true,originalSaveUnchanged=true,
            sourceSha256=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original)).ToLowerInvariant()},new JsonSerializerOptions {WriteIndented=true}));
    }
}
