using System.Text.Json;
using System.Text.Json.Nodes;
using SssjServer.Game.Config;
using SssjServer.Game.Handlers;
using Xunit;

namespace SssjServer.Game.Tests;
public class WeaponGrowthTransactionTests
{
    private static Item Weapon(FeatureHarness h,uint guid=5000,uint level=1,uint particular=2,uint templateLevel=2)
    {var item=new Item {Guid=guid,Genre=2,Detail=1,Particular=particular,Level=templateLevel,Count=1,EnhanceLevel=level};h.Player.Items.Add(item);h.Player.SetMoney(2,1000000);return item;}
    private static Item Fluid(FeatureHarness h,uint count=10)
    {var i=new Item {Guid=6000,Genre=7,Detail=3,Particular=1,Level=1,Count=count};h.Player.Items.Add(i);return i;}
    private static Item AttachedPart(FeatureHarness h,uint owner)
    {var i=new Item {Guid=7000,Genre=4,Detail=1,Particular=1,Level=4,Count=1,OwnGuid=owner,Skills=new() {new() {SkillType=7,SkillId=1,SkillLevel=3}}};h.Player.Items.Add(i);return i;}
    private static JsonObject Request(int cmd,Item target,params uint[] material)=>cmd==2
        ? new() {["nCmd"]=cmd,["tbGuid"]=new JsonArray(material.Select(x=>JsonValue.Create(x)).ToArray())}
        : new() {["nCmd"]=cmd,["nGuid"]=target.Guid,["tbGuid"]=new JsonArray(material.Select(x=>new JsonArray(x,1)).ToArray<JsonNode>()),
            ["nExpectedLevel"]=target.EnhanceLevel,["nExpectedExp"]=target.EnhanceExp,["nExpectedBreak"]=target.BreakLevel};
    private static Task Send(FeatureHarness h,JsonObject request)=>h.DispatchFunctionAsync("WeaponLogicMsg",request.ToJsonString());
    private static JsonObject Reply(FeatureHarness h)=>JsonNode.Parse(h.LastOutbound.Json)!.AsObject();
    private static void Ok(FeatureHarness h)=>Assert.Equal(0,Reply(h)["nError"]!.GetValue<int>());
    private static void Bad(FeatureHarness h)=>Assert.NotEqual(0,Reply(h)["nError"]!.GetValue<int>());
    private static string Disk(FeatureHarness h)=>Path.Combine(h.Module.Store.DirectoryPath,h.Player.Account+".player.json");
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task SaveFailureRestoresEveryObjectCountOwnerMoneyAndDiskBeforeAnySuccessPush(int op)
    {
        using var h=await FeatureHarness.CreateAsync("growth-rollback-"+op);var target=Weapon(h,level:op==3?40u:1u);var material=op==1?Fluid(h):Weapon(h,5001);
        var consumedWeapon=op==2?target:material;var part=AttachedPart(h,consumedWeapon.Guid);consumedWeapon.Inlay=new() {Barrel=part.Guid};var inlay=consumedWeapon.Inlay;
        var extra=new JsonObject { ["kept"]=3};h.Player.Extra["growth-test"]=extra;
        h.Module.Store.SaveRequired(h.Player);var disk=File.ReadAllBytes(Disk(h));string original=JsonSerializer.Serialize(h.Player);var items=h.Player.Items.ToArray();var attrs=target.Attrs;var skills=target.Skills;uint next=h.Player.NextGuid;
        Directory.CreateDirectory(Disk(h)+".tmp");
        try
        {
            await Send(h,Request(op,target,op==2?target.Guid:material.Guid));Bad(h);
            Assert.Equal(original,JsonSerializer.Serialize(h.Player));Assert.Equal(items,h.Player.Items);Assert.Same(attrs,target.Attrs);Assert.Same(skills,target.Skills);
            Assert.Same(inlay,consumedWeapon.Inlay);Assert.Same(extra,h.Player.Extra["growth-test"]);Assert.Equal(next,h.Player.NextGuid);Assert.Equal(disk,File.ReadAllBytes(Disk(h)));Assert.Empty(h.PushedPf);
        }
        finally{Directory.Delete(Disk(h)+".tmp");}
        await Send(h,Request(op,target,op==2?target.Guid:material.Guid));Ok(h);
    }
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task ConsumingWeaponReleasesItsPartsWithoutDeletingOrChangingTheirSkills(int op)
    {
        using var h=await FeatureHarness.CreateAsync("growth-parts-"+op);var target=Weapon(h,level:op==3?40u:1u);var material=Weapon(h,5001);var consumed=op==2?target:material;
        var part=AttachedPart(h,consumed.Guid);consumed.Inlay=new() {Barrel=part.Guid};string skills=JsonSerializer.Serialize(part.Skills);
        await Send(h,Request(op,target,consumed.Guid));Ok(h);Assert.DoesNotContain(h.Player.Items,i=>i.Guid==consumed.Guid);
        Assert.Contains(part,h.Player.Items);Assert.Equal(0u,part.OwnGuid);Assert.Equal(skills,JsonSerializer.Serialize(part.Skills));
        Assert.Equal(0u,h.Module.Store.Load(h.Player.Account)!.Items.Single(i=>i.Guid==part.Guid).OwnGuid);
    }
    [Theory]
    [InlineData(1)] [InlineData(3)]
    public async Task SnapshotReplayOrConcurrentRequestSpendsExactlyOnce(int op)
    {
        using var h=await FeatureHarness.CreateAsync("growth-replay-"+op);var target=Weapon(h,level:op==3?40u:1u);var mat=op==1?Fluid(h):Weapon(h,5001);var request=Request(op,target,mat.Guid);
        await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Task.Run(()=>Send(h,request))));
        Assert.Equal(1,h.Outbound.Count(x=>JsonNode.Parse(x.Json)!["nError"]!.GetValue<int>()==0));Assert.Equal(op==1?999500:980000,h.Player.GetMoney(2));
        var disk=File.ReadAllBytes(Disk(h));await Send(h,request);Bad(h);Assert.Equal(disk,File.ReadAllBytes(Disk(h)));
        if(op==1){Assert.Equal(9u,mat.Count);await Send(h,Request(op,target,mat.Guid));Ok(h);Assert.Equal(8u,mat.Count);}
    }
    [Theory]
    [InlineData(1)] [InlineData(3)]
    public async Task PendingCalibrationTargetCannotBeStrengthenedOrBroken(int op)
    {
        using var h=await FeatureHarness.CreateAsync("growth-pending-target-"+op);var target=Weapon(h,level:40);var mat=op==1?Fluid(h):Weapon(h,5001);
        target.Skills.Add(new() {SkillType=4,SkillId=40507,SkillLevel=8});string before=JsonSerializer.Serialize(h.Player);
        await Send(h,Request(op,target,mat.Guid));Bad(h);Assert.Equal(before,JsonSerializer.Serialize(h.Player));
    }
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task DuplicateTargetOrMaterialGuidCannotSelectAnArbitraryInstance(int op)
    {
        using var h=await FeatureHarness.CreateAsync("growth-duplicate-"+op);var target=Weapon(h,level:40);var material=Weapon(h,5001);
        h.Player.Items.Add(new() {Guid=op==2?target.Guid:material.Guid,Genre=9,Count=999});string before=JsonSerializer.Serialize(h.Player);
        await Send(h,Request(op,target,op==2?target.Guid:material.Guid));Bad(h);Assert.Equal(before,JsonSerializer.Serialize(h.Player));
    }
    [Theory]
    [InlineData(1,"string")] [InlineData(1,"float")] [InlineData(1,"negative")] [InlineData(3,"string")] [InlineData(3,"float")] [InlineData(3,"negative")]
    public async Task TypedPositiveUintTargetIsRequired(int op,string fault)
    {
        using var h=await FeatureHarness.CreateAsync("growth-typed-"+op+fault);var target=Weapon(h,uint.MaxValue,40);var material=Weapon(h,5001);
        var request=Request(op,target,material.Guid);request["nGuid"]=fault=="string"?JsonValue.Create(target.Guid.ToString()):fault=="float"?JsonValue.Create(5000.5):JsonValue.Create(-1);string before=JsonSerializer.Serialize(h.Player);
        await Send(h,request);Bad(h);Assert.Equal(before,JsonSerializer.Serialize(h.Player));
    }
    [Fact]
    public async Task FullUintTargetGuidWorksWithoutSignedIntTruncation()
    {using var h=await FeatureHarness.CreateAsync("growth-full-guid");var target=Weapon(h,uint.MaxValue);var fluid=Fluid(h);await Send(h,Request(1,target,fluid.Guid));Ok(h);Assert.True(target.EnhanceLevel>1);}
    [Theory]
    [InlineData("locked")] [InlineData("missing")] [InlineData("duplicate")] [InlineData("equipped-owner")] [InlineData("formation")] [InlineData("pending")] [InlineData("malformed")]
    public async Task DecompositionRejectsTheWholeBatchIncludingAnyValidItem(string fault)
    {
        using var h=await FeatureHarness.CreateAsync("growth-decompose-batch-"+fault);var valid=Weapon(h);var invalid=Weapon(h,5001);
        if(fault=="locked")invalid.LockOn=1;if(fault=="equipped-owner")invalid.OwnGuid=20;
        if(fault=="pending")invalid.Skills.Add(new() {SkillType=4,SkillId=40507,SkillLevel=10});
        if(fault=="formation"){var formation=new Formation {Id=99};formation.Slots.Add(new() {WeaponGuid=invalid.Guid});h.Player.Formations.Add(formation);}
        var request=Request(2,valid,valid.Guid,invalid.Guid);
        if(fault=="missing")request["tbGuid"]=new JsonArray(valid.Guid,999999);
        if(fault=="duplicate")request["tbGuid"]=new JsonArray(valid.Guid,valid.Guid);
        if(fault=="malformed")request["tbGuid"]=new JsonArray(valid.Guid,new JsonArray(invalid.Guid,1));
        h.Module.Store.SaveRequired(h.Player);var disk=File.ReadAllBytes(Disk(h));string before=JsonSerializer.Serialize(h.Player);
        await Send(h,request);Bad(h);Assert.Equal(before,JsonSerializer.Serialize(h.Player));Assert.Equal(disk,File.ReadAllBytes(Disk(h)));Assert.Empty(h.PushedPf);
    }
    [Fact]
    public async Task ZeroProbabilityReturnsNothingAndGuaranteedRewardsReallyArrive()
    {
        using var h=await FeatureHarness.CreateAsync("growth-return-probabilities");var white=Weapon(h);await Send(h,Request(2,white,white.Guid));Ok(h);
        Assert.Empty(Reply(h)["tbParam"]![1]!.AsArray());Assert.DoesNotContain(h.Player.Items,i=>i.Genre==15 && i.Detail==20);
        var purple=Weapon(h,5001,particular:6,templateLevel:1);var table=WeaponTable.Load(TestPaths.SettingDir);var rarity=table.Find(1,6,1)!.Rarity;
        await Send(h,Request(2,purple,purple.Guid));Ok(h);
        var expected=CardTable.Load(TestPaths.SettingDir).DecomposeItems(rarity,2).Where(d=>d.Probability==10000).ToArray();Assert.NotEmpty(expected);
        Assert.Equal(expected.Length,Reply(h)["tbParam"]![1]!.AsArray().Count);
        Assert.Equal(expected.Sum(d=>d.N),h.Player.GetMoney(16));
    }
    [Theory]
    [InlineData("gold")] [InlineData("equipment-token")]
    public async Task OverflowOrInvalidRewardDestinationCannotDeleteWeapons(string fault)
    {
        using var h=await FeatureHarness.CreateAsync("growth-overflow-"+fault);var w=Weapon(h,particular:6,templateLevel:1);
        if(fault=="gold")h.Player.SetMoney(2,int.MaxValue);
        if(fault=="equipment-token")h.Player.SetMoney(16,int.MaxValue);
        string before=JsonSerializer.Serialize(h.Player);await Send(h,Request(2,w,w.Guid));Bad(h);Assert.Equal(before,JsonSerializer.Serialize(h.Player));
    }
    [Fact]
    public async Task OptionalLatestSaveCopyExercisesGrowthAndSalvageWithoutChangingTheSource()
    {
        string? path=Environment.GetEnvironmentVariable("SSSJ_WEAPON_GROWTH_SAVE");if(string.IsNullOrEmpty(path))return;
        byte[] source=File.ReadAllBytes(path);var outcomes=new List<object>();var table=WeaponTable.Load(TestPaths.SettingDir);
        foreach(int op in new[] {1,2})
        {
            var player=JsonSerializer.Deserialize<PlayerStore.PlayerDto>(source,PlayerStore.JsonOptions)!.ToPlayer();
            using var h=await FeatureHarness.CreateAsync("growth-save-copy-"+op);h.Session.Tag=player;
            var target=player.Items.First(i=>i.Genre==2 && i.Count==1 && i.LockOn==0 && i.OwnGuid==0 && !i.Skills.Any(s=>s.SkillType==4)
                && !player.Formations.Any(f=>f.Slots.Any(s=>s.WeaponGuid==i.Guid)) && table.Find(i.Detail,i.Particular,i.Level) is not null);
            var fluid=player.Items.First(i=>i.Genre==7 && i.Detail==3 && i.Particular==1 && i.Level==1 && i.Count>0 && i.LockOn==0 && i.OwnGuid==0);
            var root=JsonSerializer.SerializeToNode(player)!.AsObject();var unrelated=(JsonObject)root.DeepClone();unrelated.Remove("Items");unrelated.Remove("Money");
            var oldItems=player.Items.ToDictionary(i=>i.Guid,i=>JsonSerializer.Serialize(i));var oldSkills=target.Skills;var oldAttrs=target.Attrs;var oldInlay=target.Inlay;
            int money=player.GetMoney(2);await Send(h,Request(op,target,op==1?fluid.Guid:target.Guid));Ok(h);
            var after=JsonSerializer.SerializeToNode(player)!.AsObject();after.Remove("Items");after.Remove("Money");Assert.True(JsonNode.DeepEquals(unrelated,after));
            foreach(var item in player.Items.Where(i=>i.Guid!=target.Guid && i.Guid!=(op==1?fluid.Guid:0u)))
            {
                var old=JsonNode.Parse(oldItems[item.Guid])!;
                if(op==2 && item.Genre==4 && old["OwnGuid"]!.GetValue<uint>()==target.Guid)old["OwnGuid"]=0;
                Assert.True(JsonNode.DeepEquals(old,JsonSerializer.SerializeToNode(item)),item.Guid.ToString());
            }
            if(op==1){Assert.Same(oldSkills,target.Skills);Assert.Same(oldAttrs,target.Attrs);Assert.Same(oldInlay,target.Inlay);Assert.Equal(money-500,player.GetMoney(2));}
            else Assert.DoesNotContain(player.Items,i=>i.Guid==target.Guid);
            var saved=h.Module.Store.Load(player.Account)!;Assert.Equal(JsonSerializer.Serialize(player.Items),JsonSerializer.Serialize(saved.Items));
            outcomes.Add(new {operation=op,target=target.Guid,persisted=true,unrelatedProgressPreserved=true});
        }
        Assert.Equal(source,File.ReadAllBytes(path));File.WriteAllText(path+".preview.json",JsonSerializer.Serialize(new {status="passed",operations=outcomes,originalSaveUnchanged=true,
            sourceSha256=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source)).ToLowerInvariant()},new JsonSerializerOptions {WriteIndented=true}));
    }
}
