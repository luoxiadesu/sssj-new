using System.Text.Json;
using System.Text.Json.Nodes;
using SssjServer.Game.Config;
using SssjServer.Game.Handlers;
using Xunit;

namespace SssjServer.Game.Tests;
public class LocalWeaponCalibrationTests
{
    private static Item Add(FeatureHarness h,uint detail=1,uint particular=6,uint guid=5000)
    {var w=new Item {Guid=guid,Genre=2,Detail=detail,Particular=particular,Level=1,Count=1,EnhanceLevel=40,BreakLevel=2};h.Player.Items.Add(w);return w;}
    private static Item Material(FeatureHarness h,uint count=30,uint guid=6000)
    {var i=new Item {Guid=guid,Genre=7,Detail=8,Particular=1,Level=4,Count=count};h.Player.Items.Add(i);h.Player.SetMoney(2,50000000);return i;}
    private static Task Send(FeatureHarness h,Item w,int cmd=4,int version=0,int select=2,bool local=true)=>h.DispatchFunctionAsync("WeaponLogicMsg",new JsonObject
        {["nCmd"]=cmd,["nGuid"]=w.Guid,["nLocalCalibration"]=local?1:0,[cmd==4?"nBaseVersion":"nCandidateVersion"]=version,["nSelect"]=select}.ToJsonString());
    private static JsonObject Reply(FeatureHarness h)=>JsonNode.Parse(h.LastOutbound.Json)!.AsObject();
    private static void Ok(FeatureHarness h)=>Assert.Equal(0,Reply(h)["nError"]!.GetValue<int>());
    private static void Bad(FeatureHarness h)=>Assert.NotEqual(0,Reply(h)["nError"]!.GetValue<int>());
    private static string Disk(FeatureHarness h)=>Path.Combine(h.Module.Store.DirectoryPath,h.Player.Account+".player.json");
    private static string Fields(Item w)=>JsonSerializer.Serialize(w.Skills);
    [Fact]
    public async Task EveryRealTemplateUsesTheNativeCritPairWithReservedZeroSlotWhenNoFixedSkill()
    {
        using var h=await FeatureHarness.CreateAsync("local-calibration-all");Material(h,1000);
        var raw=SettingTable.Load(Path.Combine(TestPaths.SettingDir,"Weapon.txt"))!;var table=WeaponCalibrationTable.Load(TestPaths.SettingDir);var fixtures=new List<object>();uint guid=7000;
        h.Module.FindFeature<WeaponFeature>()!.LocalCalibrationDraw=_=>9;int count=0;
        foreach(var row in raw.Rows)
        {
            var w=new Item {Guid=guid++,Genre=2,Detail=(uint)raw.Int(row,"Detail"),Particular=(uint)raw.Int(row,"Particular"),Level=(uint)raw.Int(row,"Level"),Count=1,BreakLevel=2,EnhanceLevel=40};
            h.Player.Items.Add(w);await Send(h,w);Ok(h);var rule=table.Get(w)!;count++;
            Assert.Equal(new uint[] {40507,40510},w.Skills.Where(s=>s.SkillType==4).Select(s=>s.SkillId));
            Assert.DoesNotContain(w.Skills,s=>s.SkillType==2 && s.SkillId is 40507 or 40510);
            await Send(h,w,5,1);Ok(h);var current=w.Skills.Where(s=>s.SkillType==2).ToArray();int prefix=Math.Max(1,rule.Fixed.Count);
            Assert.Equal(prefix+2,current.Length);if(rule.Fixed.Count==0){Assert.Equal(0u,current[0].SkillId);Assert.Equal(0u,current[0].SkillLevel);}
            Assert.Equal(rule.Fixed.Select(x=>(uint)x),current.Take(rule.Fixed.Count).Select(s=>s.SkillId));
            Assert.Equal(new uint[] {40507,40510},current.Skip(prefix).Select(s=>s.SkillId));Assert.All(current.Skip(prefix),s=>Assert.Equal(10u,s.SkillLevel));
            Assert.Equal(Fields(w),Fields(h.Module.Store.Load(h.Player.Account)!.Items.Single(i=>i.Guid==w.Guid)));
            var packet=GameNotify.BuildItemInfo(w);fixtures.Add(new {detail=w.Detail,particular=w.Particular,level=w.Level,fixedCount=rule.Fixed.Count,
                skillinfo=packet.Skillinfo.Select(s=>new uint[] {(uint)s.Skilltype,s.Skillid,s.Skilllevel}).ToArray()});
            _=h.PushedPf;
        }
        Assert.Equal(140,count);Assert.Equal(50000000-140*2500,h.Player.GetMoney(2));
        string? path=Environment.GetEnvironmentVariable("SSSJ_LOCAL_CALIBRATION_PACKETS");if(!string.IsNullOrEmpty(path))File.WriteAllText(path,JsonSerializer.Serialize(fixtures));
    }
    [Theory]
    [InlineData(1)] [InlineData(2)]
    public async Task KeepOrAcceptIsAtomicAndOldPacketsCannotApplyToAnotherGeneration(int selection)
    {
        using var h=await FeatureHarness.CreateAsync("local-calibration-choice-"+selection);var w=Add(h);var mat=Material(h);var rule=WeaponCalibrationTable.Load(TestPaths.SettingDir).Get(w)!;
        w.Skills=rule.Fixed.Select(id=>new ItemSkill {SkillType=2,SkillId=(uint)id,SkillLevel=3}).ToList();string old=Fields(w);
        await Send(h,w);Ok(h);await Send(h,w,5,1,selection);Ok(h);
        if(selection==1)Assert.Equal(old,Fields(w));else Assert.Equal(2,w.Skills.Count(s=>s.SkillType==2 && s.SkillId is 40507 or 40510));
        var disk=File.ReadAllBytes(Disk(h));await Send(h,w,5,1,selection);Ok(h);Assert.Equal(disk,File.ReadAllBytes(Disk(h)));
        await Send(h,w,5,1,3-selection);Bad(h);await Send(h,w);Bad(h);Assert.Equal(27u,mat.Count);
        await Send(h,w,4,1);Ok(h);string pending=Fields(w);await Send(h,w,5,1,2);Bad(h);Assert.Equal(pending,Fields(w));
        await Send(h,w,5,2,2);Ok(h);Assert.Equal(24u,mat.Count);
    }
    [Fact]
    public async Task PendingReplayReloadAndLoginSyncDoNotRerollOrSpendAgain()
    {
        using var h=await FeatureHarness.CreateAsync("local-calibration-reload");var w=Add(h);Material(h);await Send(h,w);Ok(h);string pending=Fields(w);var disk=File.ReadAllBytes(Disk(h));
        h.Module.FindFeature<WeaponFeature>()!.LocalCalibrationDraw=_=>throw new Exception("No reroll");
        await Send(h,w);Ok(h);Assert.Equal(pending,Fields(w));Assert.Equal(disk,File.ReadAllBytes(Disk(h)));
        var loaded=h.Module.Store.Load(h.Player.Account)!;h.Session.Tag=loaded;await Send(h,w);Ok(h);Assert.Equal(disk,File.ReadAllBytes(Disk(h)));
        h.Module.RunLoginHooksForTest(h.Session,loaded);var sync=h.Outbound.Where(x=>x.Function=="WeaponLogicMsg").Select(x=>JsonNode.Parse(x.Json)!).Last(x=>x["syncOnly"]?.GetValue<bool>()==true);
        Assert.True(sync["localCalibrationAvailable"]!.GetValue<bool>());Assert.Equal(1,sync["versions"]!["5000"]!.GetValue<int>());Assert.True(sync["pending"]!["5000"]!.GetValue<bool>());
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task FailedSaveRestoresSkillsStacksMoneyOrderAndOriginalExtraRoot(bool choose)
    {
        using var h=await FeatureHarness.CreateAsync("local-calibration-rollback-"+choose);var w=Add(h);var mat=Material(h,count:2);Material(h,count:1,guid:6001);
        if(choose){await Send(h,w);Ok(h);}else h.Module.Store.SaveRequired(h.Player);
        var skills=w.Skills;var items=h.Player.Items.ToArray();var extra=h.Player.Extra.GetValueOrDefault(WeaponFeature.LocalCalibrationKey);var disk=File.ReadAllBytes(Disk(h));int money=h.Player.GetMoney(2);uint count=mat.Count;
        Directory.CreateDirectory(Disk(h)+".tmp");
        try
        {await Send(h,w,choose?5:4,choose?1:0);Bad(h);Assert.Same(skills,w.Skills);Assert.Equal(items,h.Player.Items);Assert.Equal(count,mat.Count);Assert.Equal(money,h.Player.GetMoney(2));Assert.Same(extra,h.Player.Extra.GetValueOrDefault(WeaponFeature.LocalCalibrationKey));Assert.Equal(disk,File.ReadAllBytes(Disk(h)));}
        finally{Directory.Delete(Disk(h)+".tmp");}
    }
    [Theory]
    [InlineData("money")] [InlineData("materials")] [InlineData("locked")] [InlineData("duplicate-material-guid")] [InlineData("duplicate-target-guid")]
    [InlineData("legacy-pending")] [InlineData("bad-current")] [InlineData("bad-random")] [InlineData("bad-version")] [InlineData("unknown-template")]
    public async Task RejectedRequestsDoNotMutateAnything(string fault)
    {
        using var h=await FeatureHarness.CreateAsync("local-calibration-invalid-"+fault);var w=Add(h);var material=Material(h);
        if(fault=="money")h.Player.SetMoney(2,2499);if(fault=="materials")material.Count=2;if(fault=="locked")material.LockOn=1;
        if(fault=="duplicate-material-guid")h.Player.Items.Add(new() {Guid=material.Guid,Count=1});
        if(fault=="duplicate-target-guid")h.Player.Items.Add(new() {Guid=w.Guid,Count=1});
        if(fault=="legacy-pending")w.Skills.Add(new() {SkillType=4,SkillId=40076,SkillLevel=7});
        if(fault=="bad-current")w.Skills.Add(new() {SkillType=2,SkillId=999999,SkillLevel=1});
        if(fault=="bad-random")h.Module.FindFeature<WeaponFeature>()!.LocalCalibrationDraw=n=>n;
        if(fault=="unknown-template")w.Particular=999999;
        h.Module.Store.SaveRequired(h.Player);var disk=File.ReadAllBytes(Disk(h));string before=JsonSerializer.Serialize(h.Player);
        await Send(h,w,version:fault=="bad-version"?1:0);Bad(h);Assert.Equal(before,JsonSerializer.Serialize(h.Player));Assert.Equal(disk,File.ReadAllBytes(Disk(h)));
    }
    [Fact]
    public async Task LegacyPaidCandidateStillResolvesWithoutLocalProtocolFlag()
    {
        using var h=await FeatureHarness.CreateAsync("local-calibration-legacy");var w=Add(h);Material(h);
        var row=WeaponCalibrationTable.Load(TestPaths.SettingDir).Get(w)!;
        foreach(int id in row.Fixed)w.Skills.Add(new() {SkillType=2,SkillId=(uint)id,SkillLevel=1});
        foreach(int id in row.Additional){w.Skills.Add(new() {SkillType=2,SkillId=(uint)id,SkillLevel=2});w.Skills.Add(new() {SkillType=4,SkillId=(uint)id,SkillLevel=8});}
        await Send(h,w,5,local:false);Ok(h);Assert.All(w.Skills.Where(s=>s.SkillType==2).Skip(row.Fixed.Count),s=>Assert.Equal(8u,s.SkillLevel));Assert.DoesNotContain(w.Skills,s=>s.SkillType==4);
    }
    [Fact]
    public async Task ConcurrentGenerationReplaysOneVersionWithOneCharge()
    {
        using var h=await FeatureHarness.CreateAsync("local-calibration-parallel");var w=Add(h);var mat=Material(h);
        await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Task.Run(()=>Send(h,w))));
        Assert.Equal(27u,mat.Count);Assert.Equal(50000000-2500,h.Player.GetMoney(2));Assert.Equal(2,w.Skills.Count(s=>s.SkillType==4));
        Assert.All(h.Outbound.Where(x=>x.Function=="WeaponLogicMsg"),x=>Assert.Equal(0,JsonNode.Parse(x.Json)!["nError"]!.GetValue<int>()));
    }
    [Fact]
    public async Task MalformedStoredStageCannotBreakLoginAndCannotGenerate()
    {
        using var h=await FeatureHarness.CreateAsync("local-calibration-bad-stage");var w=Add(h);Material(h);
        h.Player.Extra[WeaponFeature.LocalCalibrationKey]=new JsonObject {["5000"]=new JsonObject {["sequence"]=1,["stage"]=3}};
        h.Module.RunLoginHooksForTest(h.Session,h.Player);await Send(h,w,version:1);Bad(h);Assert.Equal(50000000,h.Player.GetMoney(2));Assert.Empty(w.Skills);
    }
    [Fact]
    public async Task OptionalLatestSaveCopyPreservesLegacyUntilChoiceAndOtherProgressCompletely()
    {
        string? path=Environment.GetEnvironmentVariable("SSSJ_LOCAL_CALIBRATION_SAVE");if(string.IsNullOrEmpty(path))return;
        byte[] source=File.ReadAllBytes(path);var player=JsonSerializer.Deserialize<PlayerStore.PlayerDto>(source,PlayerStore.JsonOptions)!.ToPlayer();
        using var h=await FeatureHarness.CreateAsync("local-calibration-save-copy");h.Session.Tag=player;
        var table=WeaponCalibrationTable.Load(TestPaths.SettingDir);var w=player.Items.First(i=>i.Genre==2 && i.Count==1 && table.Get(i) is {} row && WeaponCalibration.Baseline(i,row) is not null && !i.Skills.Any(s=>s.SkillType==4));
        string old=JsonSerializer.Serialize(w.Skills.Where(s=>s.SkillType==2));var original=JsonSerializer.SerializeToNode(player)!.AsObject();
        var unrelated=(JsonObject)original.DeepClone();unrelated.Remove("Items");unrelated.Remove("Money");unrelated.Remove("Extra");
        var others=player.Items.Where(i=>i.Guid!=w.Guid && !(i.Genre==7 && i.Detail==8 && i.Particular==1 && i.Level==4)).ToDictionary(i=>i.Guid,i=>JsonSerializer.Serialize(i));
        int gold=player.GetMoney(2);await Send(h,w);Ok(h);Assert.Equal(old,JsonSerializer.Serialize(w.Skills.Where(s=>s.SkillType==2)));
        await Send(h,w,5,1);Ok(h);Assert.Equal(gold-2500,player.GetMoney(2));Assert.Equal(2,w.Skills.Count(s=>s.SkillType==2 && s.SkillId is 40507 or 40510));
        foreach(var item in player.Items.Where(i=>others.ContainsKey(i.Guid)))Assert.Equal(others[item.Guid],JsonSerializer.Serialize(item));
        var after=JsonSerializer.SerializeToNode(player)!.AsObject();after.Remove("Items");after.Remove("Money");after.Remove("Extra");Assert.True(JsonNode.DeepEquals(unrelated,after));
        var beforeExtra=original["Extra"]!.AsObject();var afterExtra=JsonSerializer.SerializeToNode(player.Extra)!.AsObject();afterExtra.Remove(WeaponFeature.LocalCalibrationKey);beforeExtra.Remove(WeaponFeature.LocalCalibrationKey);Assert.True(JsonNode.DeepEquals(beforeExtra,afterExtra));
        Assert.Equal(Fields(w),Fields(h.Module.Store.Load(player.Account)!.Items.Single(i=>i.Guid==w.Guid)));Assert.Equal(source,File.ReadAllBytes(path));
        File.WriteAllText(path+".preview.json",JsonSerializer.Serialize(new {status="passed",target=w.Guid,legacyKeptUntilChoice=true,unrelatedProgressPreserved=true,originalSaveUnchanged=true,
            sourceSha256=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source)).ToLowerInvariant()},new JsonSerializerOptions {WriteIndented=true}));
    }
}
