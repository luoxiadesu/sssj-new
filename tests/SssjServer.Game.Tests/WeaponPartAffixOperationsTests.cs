using System.Text.Json;
using System.Text.Json.Nodes;
using SssjServer.Game.Config;
using SssjServer.Game.Handlers;
using Xunit;

namespace SssjServer.Game.Tests;

public class WeaponPartAffixOperationsTests
{
    private static WeaponPartTable Table()=>WeaponPartTable.Load(TestPaths.SettingDir);
    private static Item Target(FeatureHarness h,uint rarity=4,uint detail=1,int count=1)
    {
        var item=new Item {Guid=5001,Genre=4,Detail=detail,Particular=1,Level=rarity,Count=1};var rule=Table().Get(item)!;
        Set(item,new(rule.Attributes.Select(a=>new ItemAttr {AType=a.Type,AValue=a.Minimum}).ToArray(),new ItemAttr[] {new(),new(),new()},
            rule.NormalPool.Take(count).Select(id=>new WeaponPartAffix(id,3,1)).ToArray(),Array.Empty<WeaponPartAffix>(),13,0,10));
        h.Player.Items.Add(item);h.Player.SetMoney(2,500000);return item;
    }
    private static void Set(Item p,WeaponPartData data){var f=data.Encode();p.Attrs=f.Attributes;p.Skills=f.Skills;}
    private static WeaponPartData Data(Item p){Assert.True(WeaponPartData.TryDecode(p,Table().Get(p)!,out var d));return d!;}
    private static Item Stack(FeatureHarness h,int op,uint guid=6001,uint count=12,uint rarity=4)
    {
        var p=new Item {Guid=guid,Count=count,Genre=op==1?9u:7u,Detail=op==1?22u:5u,Particular=op==1?1u:op==2?1u:2u,Level=op==1?rarity:4u};
        h.Player.Items.Add(p);return p;
    }
    private static JsonObject Request(Item p,int op,int version=0,int ssr=3,params uint[] ids)=>new()
    { ["partGuid"]=p.Guid,["nType"]=op,["nBaseVersion"]=version,["remainOrgPlus"]=true,["srCoinNum"]=0,["ssrCoinNum"]=op==1?ssr:0,
        ["ItemGuids"]=new JsonArray(ids.Select(g=>JsonValue.Create(g)).ToArray()) };
    private static Task Generate(FeatureHarness h,JsonObject request)=>h.DispatchLuaCallAsync(351,request.ToJsonString());
    private static Task Save(FeatureHarness h,bool choice,int type=1,int version=1)=>h.DispatchLuaCallAsync(352,
        new JsonObject {["guid"]=5001,["bNew"]=choice,["nType"]=type,["nCandidateVersion"]=version}.ToJsonString());
    private static JsonObject Reply(FeatureHarness h)=>JsonNode.Parse(h.LastOutbound.Json)!["tbParam"]!.AsObject();
    private static void Ok(FeatureHarness h)=>Assert.False(Reply(h).ContainsKey("nError"),Reply(h).ToJsonString());
    private static void Fail(FeatureHarness h)=>Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());
    private static string Fields(Item p)=>JsonSerializer.Serialize(new {p.Attrs,p.Skills});
    private static string Disk(FeatureHarness h)=>Path.Combine(h.Module.Store.DirectoryPath,h.Player.Account+".player.json");
    private static JsonObject Entry(FeatureHarness h)=>h.Player.Extra[WeaponPartsRefitFeature.RewriteKey]!["5001"]!.AsObject();

    [Theory]
    [InlineData(1,false)] [InlineData(1,true)] [InlineData(2,false)] [InlineData(2,true)] [InlineData(3,true)]
    public async Task AllEightTemplatesHaveCorrectCostsFieldsConfirmationAndPersistence(int op,bool accept)
    {
        var packets=new List<object>();
        foreach(uint rarity in new uint[] {3,4})foreach(uint detail in new uint[] {1,2,3,4})
        {
            using var h=await FeatureHarness.CreateAsync($"affix-{op}-{accept}-{rarity}-{detail}");var p=Target(h,rarity,detail);var resource=Stack(h,op);
            var before=Data(p);h.Module.FindFeature<WeaponPartsRefitFeature>()!.RewriteDraw=n=>n-1;
            await Generate(h,Request(p,op));Ok(h);var next=Data(p);var row=Table().Get(p)!;
            Assert.Equal(before.Attributes.Select(a=>a.AValue),next.Attributes.Select(a=>a.AValue));
            Assert.All(next.PendingAttributes,a=>Assert.Equal(0u,a.AType));Assert.Equal(before.Special,next.Special);
            Assert.Equal(500000-(op==1?(rarity==4?20000:15000):(rarity==4?25000:20000)),h.Player.GetMoney(2));
            int spent=op==1?3:rarity==4?2:1;Assert.Equal(12u-(uint)spent,resource.Count);
            Assert.Equal(op==1?40:10+20*spent,next.SpecialProgress);
            if(op==3)
            {
                Assert.Empty(next.Pending);Assert.Equal(before.Original[0] with {ChargePoint=2},next.Original[0]);
                Assert.Equal(next.Original[0].Id,Reply(h)["id"]!.GetValue<int>());Assert.Equal("complete",Entry(h)["stage"]!.GetValue<string>());
            }
            else
            {
                Assert.Equal(before.Original,next.Original);Assert.Equal(op==2?2:1,next.Pending.Count);
                if(op==2)Assert.Equal(before.Original[0],next.Pending[0]);
                Assert.Equal(row.MaximumPoint,next.Pending[^1].OriginalPoint);Assert.Equal(0,next.Pending[^1].ChargePoint);
                Assert.Equal(next.Pending.Count,next.Pending.Select(a=>a.Id).Distinct().Count());Packet("pending");
                await Save(h,accept);Ok(h);var resolved=Data(p);
                Assert.Equal(accept?next.Pending:before.Original,resolved.Original);Assert.Empty(resolved.Pending);
                Assert.Equal("complete",Entry(h)["stage"]!.GetValue<string>());
            }
            Assert.Equal(Fields(p),Fields(h.Module.Store.Load(h.Player.Account)!.Items.Single(i=>i.Guid==5001)));Packet("resolved");
            void Packet(string stage)
            {var packet=GameNotify.BuildItemInfo(p);packets.Add(new {op,accept,rarity,detail,stage,
                attrs=packet.Attrlist.Select(a=>new long[] {a.Atype,a.Avalue}).ToArray(),
                skills=packet.Skillinfo.Select(s=>new long[] {s.Skilltype,s.Skillid,s.Skilllevel}).ToArray()});}
        }
        string? directory=Environment.GetEnvironmentVariable("SSSJ_AFFIX_PACKET_DIRECTORY");
        if(!string.IsNullOrEmpty(directory))File.WriteAllText(Path.Combine(directory,$"packets-{op}-{accept}.json"),JsonSerializer.Serialize(packets));
    }
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task PendingOrImmediateReplayAcrossReloadCannotChargeOrRerollAgain(int op)
    {
        using var h=await FeatureHarness.CreateAsync("affix-replay-"+op);var p=Target(h);Stack(h,op);var request=Request(p,op);
        await Generate(h,request);Ok(h);var disk=File.ReadAllBytes(Disk(h));string fields=Fields(p);
        h.Module.FindFeature<WeaponPartsRefitFeature>()!.RewriteDraw=_=>throw new Exception("Must not draw on replay");
        await Generate(h,request);Ok(h);Assert.Equal(disk,File.ReadAllBytes(Disk(h)));Assert.Equal(fields,Fields(p));
        var loaded=h.Module.Store.Load(h.Player.Account)!;h.Session.Tag=loaded;await Generate(h,request);Ok(h);Assert.Equal(disk,File.ReadAllBytes(Disk(h)));
        if(op!=3){await Save(h,true);Ok(h);disk=File.ReadAllBytes(Disk(h));await Save(h,true);Ok(h);Assert.Equal(disk,File.ReadAllBytes(Disk(h)));await Save(h,false);Fail(h);await Generate(h,request);Fail(h);}
    }
    [Theory]
    [InlineData(1,false)] [InlineData(1,true)] [InlineData(2,false)] [InlineData(2,true)] [InlineData(3,false)] [InlineData(3,true)]
    public async Task SpecialCapResolvesFirstThenNormalOrImmediateCharge(int op,bool acceptSpecial)
    {
        using var h=await FeatureHarness.CreateAsync($"affix-special-{op}-{acceptSpecial}");var p=Target(h);Stack(h,op);
        Set(p,Data(p) with {SpecialProgress=90});h.Module.FindFeature<WeaponPartsRefitFeature>()!.RewriteDraw=_=>0;
        await Generate(h,Request(p,op));Ok(h);Assert.True(Reply(h)["hasSp"]!.GetValue<bool>());
        Assert.Equal(12,Data(p).PendingSpecial);Assert.Equal(0,Data(p).SpecialProgress);int money=h.Player.GetMoney(2);
        await Save(h,true);Fail(h);await Save(h,acceptSpecial,2);Ok(h);
        Assert.Equal(acceptSpecial?12:13,Data(p).Special);Assert.Equal(0,Data(p).PendingSpecial);
        Assert.Equal(op==3?"complete":"normal",Entry(h)["stage"]!.GetValue<string>());
        byte[] disk=File.ReadAllBytes(Disk(h));await Save(h,acceptSpecial,2);Ok(h);Assert.Equal(disk,File.ReadAllBytes(Disk(h)));
        await Save(h,!acceptSpecial,2);Fail(h);
        if(op!=3){await Save(h,true);Ok(h);}else{await Save(h,true);Fail(h);await Generate(h,Request(p,op));Ok(h);}
        Assert.Equal(money,h.Player.GetMoney(2));
    }
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task GenerationFailureRestoresExactReferencesMoneyStacksLinksExtraAndDisk(int op)
    {
        using var h=await FeatureHarness.CreateAsync("affix-rollback-"+op);var p=Target(h);var stack=Stack(h,op,count:op==1?2u:1u);
        var material=new Item {Guid=7001,Genre=4,Detail=4,Particular=1,Level=4,Count=1};
        var weapon=new Item {Guid=8001,Genre=2,Count=1,Inlay=new() {Barrel=7001,Grip=8888}};
        if(op==1)h.Player.Items.AddRange(new[] {material,weapon});else Stack(h,op,6002,count:1);
        var extra=new JsonObject();h.Player.Extra[WeaponPartsRefitFeature.RewriteKey]=extra;
        var items=h.Player.Items.ToArray();var attrs=p.Attrs;var skills=p.Skills;var link=weapon.Inlay;
        h.Module.Store.SaveRequired(h.Player);var disk=File.ReadAllBytes(Disk(h));Directory.CreateDirectory(Disk(h)+".tmp");
        try
        {
            await Generate(h,op==1?Request(p,op,ssr:2,ids:new uint[] {7001}):Request(p,op));Fail(h);
            Assert.Equal("save_failed",Reply(h)["nReason"]!.GetValue<string>());Assert.Same(attrs,p.Attrs);Assert.Same(skills,p.Skills);
            Assert.Equal(items,h.Player.Items);Assert.Equal(op==1?2u:1u,stack.Count);Assert.Equal(500000,h.Player.GetMoney(2));
            Assert.Same(extra,h.Player.Extra[WeaponPartsRefitFeature.RewriteKey]);Assert.Same(link,weapon.Inlay);Assert.Equal(7001u,weapon.Inlay!.Barrel);
            Assert.Equal(disk,File.ReadAllBytes(Disk(h)));Assert.Empty(h.PushedPf);
        }
        finally{Directory.Delete(Disk(h)+".tmp");}
    }
    [Theory]
    [InlineData(1,1)] [InlineData(1,2)] [InlineData(2,1)] [InlineData(2,2)] [InlineData(3,2)]
    public async Task ConfirmationSaveFailureKeepsTheExactPendingState(int op,int type)
    {
        using var h=await FeatureHarness.CreateAsync($"affix-choice-fail-{op}-{type}");var p=Target(h);Stack(h,op);
        if(type==2)Set(p,Data(p) with {SpecialProgress=90});await Generate(h,Request(p,op));Ok(h);
        var attrs=p.Attrs;var skills=p.Skills;var extra=h.Player.Extra[WeaponPartsRefitFeature.RewriteKey];byte[] disk=File.ReadAllBytes(Disk(h));
        Directory.CreateDirectory(Disk(h)+".tmp");
        try {await Save(h,true,type);Fail(h);Assert.Same(attrs,p.Attrs);Assert.Same(skills,p.Skills);Assert.Same(extra,h.Player.Extra[WeaponPartsRefitFeature.RewriteKey]);Assert.Equal(disk,File.ReadAllBytes(Disk(h)));}
        finally{Directory.Delete(Disk(h)+".tmp");}
        await Save(h,true,type);Ok(h);
    }
    [Fact]
    public async Task ChargeChoosesOnlyNonFullAffixAndStopsAtTheRarityCap()
    {
        using var h=await FeatureHarness.CreateAsync("affix-charge-cap");var p=Target(h,rarity:3,count:2);Stack(h,3);
        var d=Data(p);Set(p,d with {Original=new[] {new WeaponPartAffix(1,3,3),new WeaponPartAffix(2,3,2)}});
        h.Module.FindFeature<WeaponPartsRefitFeature>()!.RewriteDraw=_=>0;
        await Generate(h,Request(p,3));Ok(h);Assert.Equal(2,Reply(h)["id"]!.GetValue<int>());
        Assert.All(Data(p).Original,a=>Assert.Equal(6,a.OriginalPoint+a.ChargePoint));
        byte[] disk=File.ReadAllBytes(Disk(h));await Generate(h,Request(p,3,version:1));Fail(h);Assert.Equal(disk,File.ReadAllBytes(Disk(h)));
    }
    [Fact]
    public async Task ActivationPreservesChargedExistingAffixAndCannotCreateThirdSlot()
    {
        using var h=await FeatureHarness.CreateAsync("affix-activate-charged");var p=Target(h);Stack(h,2);
        Set(p,Data(p) with {Original=new[] {new WeaponPartAffix(1,7,2)}});await Generate(h,Request(p,2));Ok(h);
        await Save(h,true);Ok(h);Assert.Equal(new WeaponPartAffix(1,7,2),Data(p).Original[0]);
        var disk=File.ReadAllBytes(Disk(h));await Generate(h,Request(p,2,version:1));Fail(h);Assert.Equal(disk,File.ReadAllBytes(Disk(h)));
    }
    [Fact]
    public async Task OverwriteTwoAffixesUsesDistinctPoolEntriesAndAcceptingDropsOnlyTheirCharge()
    {
        using var h=await FeatureHarness.CreateAsync("affix-two-overwrite");var p=Target(h,count:2);Stack(h,1);
        var d=Data(p);h.Module.FindFeature<WeaponPartsRefitFeature>()!.RewriteDraw=_=>0;
        await Generate(h,Request(p,1));Ok(h);Assert.Equal(d.Original,Data(p).Original);
        Assert.Equal(2,Data(p).Pending.Select(a=>a.Id).Distinct().Count());await Save(h,true);Ok(h);
        Assert.All(Data(p).Original,a=>Assert.Equal(0,a.ChargePoint));Assert.Equal(d.Attributes.Select(a=>a.AValue),Data(p).Attributes.Select(a=>a.AValue));
    }
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task CrossOperationAndOldGenerationOrConfirmationCannotResolveNextRevision(int op)
    {
        using var h=await FeatureHarness.CreateAsync("affix-stale-"+op);var p=Target(h);Stack(h,op);
        await Generate(h,Request(p,op));Ok(h);
        if(op!=3)
        {
            byte[] disk=File.ReadAllBytes(Disk(h));await Generate(h,Request(p,op==1?2:1));Fail(h);Assert.Equal(disk,File.ReadAllBytes(Disk(h)));
            await Save(h,false);Ok(h);
        }
        await Generate(h,Request(p,op,version:1));Ok(h);string next=Fields(p);
        await Save(h,true,version:1);Fail(h);Assert.Equal(next,Fields(p));
        await Generate(h,Request(p,op));Fail(h);Assert.Equal(next,Fields(p));
        h.Module.RunLoginHooksForTest(h.Session,h.Player);
        var sync=h.Outbound.Select(x=>JsonNode.Parse(x.Json)!["tbParam"]).OfType<JsonObject>().Last(x=>x["syncOnly"]?.GetValue<bool>()==true && x.ContainsKey("versions"));
        Assert.Equal(2,sync["versions"]!["5001"]!.GetValue<int>());
    }
    [Theory]
    [InlineData(1,"money")] [InlineData(1,"stack")] [InlineData(1,"locked")] [InlineData(1,"duplicateGuid")]
    [InlineData(1,"self")] [InlineData(1,"duplicateMaterial")] [InlineData(1,"lockedMaterial")] [InlineData(1,"candidateMaterial")]
    [InlineData(2,"money")] [InlineData(2,"stack")] [InlineData(2,"locked")] [InlineData(2,"duplicateGuid")]
    [InlineData(2,"extraCoins")] [InlineData(2,"extraParts")]
    [InlineData(3,"money")] [InlineData(3,"stack")] [InlineData(3,"locked")] [InlineData(3,"duplicateGuid")]
    [InlineData(3,"extraCoins")] [InlineData(3,"extraParts")] [InlineData(3,"missingVersion")]
    public async Task InvalidOrInsufficientInputIsCompletelyUnchanged(int op,string fault)
    {
        using var h=await FeatureHarness.CreateAsync($"affix-invalid-{op}-{fault}");var p=Target(h);var stack=Stack(h,op);var request=Request(p,op);
        if(fault=="money")h.Player.SetMoney(2,0);
        if(fault=="stack")stack.Count=0;
        if(fault=="locked")stack.LockOn=1;
        if(fault=="duplicateGuid")h.Player.Items.Add(new() {Guid=6001,Count=1});
        if(fault=="self")request["ItemGuids"]=new JsonArray(5001);
        if(fault=="duplicateMaterial")request["ItemGuids"]=new JsonArray(7001,7001);
        if(fault is "lockedMaterial" or "candidateMaterial")
        {
            var material=new Item {Guid=7001,Genre=4,Detail=1,Particular=1,Level=4,Count=1};h.Player.Items.Add(material);
            if(fault=="lockedMaterial")material.LockOn=1;
            else {var data=Data(p) with {Pending=new[] {new WeaponPartAffix(2,2,0)}};Set(material,data);}
            request["ItemGuids"]=new JsonArray(7001);
        }
        if(fault=="extraCoins")request["ssrCoinNum"]=1;
        if(fault=="extraParts")request["ItemGuids"]=new JsonArray(7001);
        if(fault=="missingVersion")request.Remove("nBaseVersion");
        h.Module.Store.SaveRequired(h.Player);var disk=File.ReadAllBytes(Disk(h));string snapshot=JsonSerializer.Serialize(h.Player);h.PushedPf.Clear();
        await Generate(h,request);Fail(h);Assert.Equal(snapshot,JsonSerializer.Serialize(h.Player));Assert.Equal(disk,File.ReadAllBytes(Disk(h)));Assert.Empty(h.PushedPf);
    }
    [Fact]
    public async Task EquippedMaterialIsRemovedAndAllStaleLinksAreCleared()
    {
        using var h=await FeatureHarness.CreateAsync("affix-material-links");var p=Target(h);Stack(h,1,count:2);
        h.Player.Items.Add(new() {Guid=7001,Genre=4,Detail=1,Particular=1,Level=4,Count=1,OwnGuid=8001});
        var w=new Item {Guid=8001,Genre=2,Count=1,Inlay=new() {Barrel=7001,Ammo=8888,Sight=7001}};h.Player.Items.Add(w);
        await Generate(h,Request(p,1,ssr:2,ids:new uint[] {7001}));Ok(h);
        Assert.DoesNotContain(h.Player.Items,i=>i.Guid==7001);Assert.Equal(0u,w.Inlay.Barrel);Assert.Equal(0u,w.Inlay.Sight);Assert.Equal(8888u,w.Inlay.Ammo);
    }
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task BadRandomOutputDoesNotConsumeOrSave(int op)
    {
        using var h=await FeatureHarness.CreateAsync("affix-bad-draw-"+op);var p=Target(h);Stack(h,op);h.Module.Store.SaveRequired(h.Player);
        var disk=File.ReadAllBytes(Disk(h));h.Module.FindFeature<WeaponPartsRefitFeature>()!.RewriteDraw=n=>n;
        await Generate(h,Request(p,op));Fail(h);Assert.Equal(disk,File.ReadAllBytes(Disk(h)));Assert.Equal(500000,h.Player.GetMoney(2));Assert.Empty(Data(p).Pending);
    }
    [Fact]
    public async Task OptionalLatestSaveCopyRunsAllThreeOperationsWithoutChangingSourceOrOtherProgress()
    {
        string? path=Environment.GetEnvironmentVariable("SSSJ_AFFIX_SAVE_PREVIEW");if(string.IsNullOrEmpty(path))return;
        byte[] source=File.ReadAllBytes(path);var outcomes=new List<object>();
        foreach(int op in new[] {1,2,3})
        {
            var player=JsonSerializer.Deserialize<PlayerStore.PlayerDto>(source,PlayerStore.JsonOptions)!.ToPlayer();
            using var h=await FeatureHarness.CreateAsync("affix-save-preview-"+op);h.Session.Tag=player;
            var part=player.Items.First(p=>p.Genre==4 && Table().Get(p) is {} rule && WeaponPartData.TryDecode(p,rule,out var d)
                && d!.Original.Count==1 && d.Original[0].OriginalPoint+d.Original[0].ChargePoint<(p.Level==4?10:6)
                && d.Pending.Count==0 && d.PendingSpecial==0 && d.PendingAttributes.All(a=>a.AType==0));
            int version=player.Extra.GetValueOrDefault(WeaponPartsRefitFeature.RewriteKey)?[part.Guid.ToString()]?["sequence"]?.GetValue<int>()??0;
            var root=JsonSerializer.SerializeToNode(player)!.AsObject();var unrelated=(JsonObject)root.DeepClone();
            unrelated.Remove("Items");unrelated.Remove("Money");unrelated.Remove("Extra");
            var extras=player.Extra.Where(kv=>kv.Key!=WeaponPartsRefitFeature.RewriteKey).ToDictionary(kv=>kv.Key,kv=>kv.Value?.ToJsonString());
            var oldItems=player.Items.ToDictionary(i=>i.Guid,i=>JsonSerializer.Serialize(i));int money=player.GetMoney(2);
            var request=Request(part,op,version);await Generate(h,request);Ok(h);
            if(Reply(h)["hasSp"]!.GetValue<bool>())await Choose(2);
            if(op!=3)await Choose(1);
            var after=JsonSerializer.SerializeToNode(player)!.AsObject();after.Remove("Items");after.Remove("Money");after.Remove("Extra");
            Assert.True(JsonNode.DeepEquals(unrelated,after));
            Assert.Equal(extras,player.Extra.Where(kv=>kv.Key!=WeaponPartsRefitFeature.RewriteKey).ToDictionary(kv=>kv.Key,kv=>kv.Value?.ToJsonString()));
            foreach(var item in player.Items.Where(i=>i.Guid!=part.Guid && !(i.Genre==9 && i.Detail==22) && !(i.Genre==7 && i.Detail==5)))
                Assert.Equal(oldItems[item.Guid],JsonSerializer.Serialize(item));
            var cost=PartsRefitTable.Load(TestPaths.SettingDir).Overwrite((int)part.Detail,(int)part.Level)!;
            Assert.Equal(money-cost.CostOf(op),player.GetMoney(2));Assert.Equal(Fields(part),Fields(h.Module.Store.Load(player.Account)!.Items.Single(i=>i.Guid==part.Guid)));
            outcomes.Add(new {operation=op,target=part.Guid,originalAffixCount=Data(part).Original.Count,persisted=true,unrelatedProgressPreserved=true});
            async Task Choose(int type)
            {await h.DispatchLuaCallAsync(352,new JsonObject {["guid"]=part.Guid,["nType"]=type,["bNew"]=true,["nCandidateVersion"]=version+1}.ToJsonString());Ok(h);}
        }
        Assert.Equal(source,File.ReadAllBytes(path));File.WriteAllText(path+".preview.json",JsonSerializer.Serialize(new {status="passed",operations=outcomes,
            originalSaveUnchanged=true,sourceSha256=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source)).ToLowerInvariant()},new JsonSerializerOptions {WriteIndented=true}));
    }
}
