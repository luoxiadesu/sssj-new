using System.Text.Json;
using System.Text.Json.Nodes;
using SssjServer.Game.Config;
using SssjServer.Game.Handlers;
using Xunit;

namespace SssjServer.Game.Tests;

public class WeaponPartRewriteTests
{
    private static WeaponPartTable Table()=>WeaponPartTable.Load(TestPaths.SettingDir);
    private static Item Target(FeatureHarness h,uint detail=1,uint rarity=4,uint guid=5001)
    {
        var p=new Item {Guid=guid,Genre=4,Detail=detail,Particular=1,Level=rarity,Count=1};
        var row=Table().Get(p)!;
        var data=new WeaponPartData(row.Attributes.Select(a=>new ItemAttr {AType=a.Type,AValue=a.Minimum}).ToArray(),new ItemAttr[] {new(),new(),new()},
            new[] {new WeaponPartAffix(row.NormalPool[0],3,2)},Array.Empty<WeaponPartAffix>(),0,0,0);
        var fields=data.Encode();p.Attrs=fields.Attributes;p.Skills=fields.Skills;h.Player.Items.Add(p);h.Player.SetMoney(2,500000);return p;
    }
    private static Item Material(FeatureHarness h,uint guid,uint rarity=4)
    {var p=new Item {Guid=guid,Genre=4,Detail=4,Particular=1,Level=rarity,Count=1};h.Player.Items.Add(p);return p;}
    private static Item Coin(FeatureHarness h,uint guid,uint count=9,uint rarity=4)
    {var p=new Item {Guid=guid,Genre=9,Detail=22,Particular=1,Level=rarity,Count=count};h.Player.Items.Add(p);return p;}
    private static JsonObject Request(Item p,bool retain=true,int sr=0,int ssr=3,int version=0,params uint[] materials)=>new()
    { ["partGuid"]=p.Guid,["nType"]=4,["remainOrgPlus"]=retain,["srCoinNum"]=sr,["ssrCoinNum"]=ssr,["nBaseVersion"]=version,
        ["ItemGuids"]=new JsonArray(materials.Select(i=>JsonValue.Create(i)).ToArray()) };
    private static Task Rewrite(FeatureHarness h,JsonObject o)=>h.DispatchLuaCallAsync(351,o.ToJsonString());
    private static Task Choose(FeatureHarness h,Item p,bool chooseNew,int type=3,int version=1)=>h.DispatchLuaCallAsync(352,
        new JsonObject {["guid"]=p.Guid,["bNew"]=chooseNew,["nType"]=type,["nCandidateVersion"]=version}.ToJsonString());
    private static JsonObject Reply(FeatureHarness h)=>JsonNode.Parse(h.LastOutbound.Json)!["tbParam"]!.AsObject();
    private static string PathOf(FeatureHarness h)=>Path.Combine(h.Module.Store.DirectoryPath,h.Player.Account+".player.json");
    private static string Fields(Item p)=>JsonSerializer.Serialize(new {p.Attrs,p.Skills});
    private static WeaponPartData Decode(Item p){Assert.True(WeaponPartData.TryDecode(p,Table().Get(p)!,out var data));return data!;}
    private static JsonObject Entry(FeatureHarness h,Item p)=>h.Player.Extra[WeaponPartsRefitFeature.RewriteKey]![p.Guid.ToString()]!.AsObject();

    [Fact]
    public async Task AllTemplatesAndBothChoicesPersistRealCandidatePackets()
    {
        var packets=new List<object>();
        foreach(uint rarity in new uint[] {3,4}) foreach(uint detail in new uint[] {1,2,3,4}) foreach(bool retain in new[] {false,true}) foreach(bool accept in new[] {false,true})
        {
            using var h=await FeatureHarness.CreateAsync($"rewrite-{rarity}-{detail}-{retain}-{accept}");
            var p=Target(h,detail,rarity);Coin(h,6001);
            var old=Decode(p);h.Module.FindFeature<WeaponPartsRefitFeature>()!.RewriteDraw=n=>n-1;
            await Rewrite(h,Request(p,retain));Assert.False(Reply(h).ContainsKey("nError"));
            var pending=Decode(p);var rule=Table().Get(p)!;
            Assert.Equal(old.Attributes.Select(a=>a.AValue),pending.Attributes.Select(a=>a.AValue));
            Assert.Equal(old.Original,pending.Original);Assert.Equal(old.Special,pending.Special);Assert.Equal(30,pending.SpecialProgress);
            for(int i=0;i<3;i++)Assert.Equal(retain && old.Attributes[i].AValue>0?old.Attributes[i].AValue:rule.Attributes[i].Maximum,pending.PendingAttributes[i].AValue);
            Assert.Equal(6u,h.Player.Items.Single(i=>i.Guid==6001).Count);
            Assert.Equal(500000-(rarity==4?20000:15000),h.Player.GetMoney(2));
            void Packet(string stage)
            {var packet=GameNotify.BuildItemInfo(p);packets.Add(new {rarity,detail,retain,accept,stage,
                attrs=packet.Attrlist.Select(a=>new long[] {a.Atype,a.Avalue}).ToArray(),
                skills=packet.Skillinfo.Select(s=>new long[] {s.Skilltype,s.Skillid,s.Skilllevel}).ToArray()});}
            Packet("pending");
            await Choose(h,p,accept);Assert.False(Reply(h).ContainsKey("nError"));var saved=Decode(p);
            Assert.Equal((accept?pending.PendingAttributes:old.Attributes).Select(a=>a.AValue),saved.Attributes.Select(a=>a.AValue));
            Assert.All(saved.PendingAttributes,a=>Assert.Equal(0u,a.AType));Assert.Equal(old.Original,saved.Original);
            Assert.Equal("complete",Entry(h,p)["stage"]!.GetValue<string>());
            Assert.Equal(Fields(p),Fields(h.Module.Store.Load(h.Player.Account)!.Items.Single(i=>i.Guid==p.Guid)));Packet("resolved");
        }
        string? output=Environment.GetEnvironmentVariable("SSSJ_REWRITE_PACKET_FIXTURES");
        if(!string.IsNullOrEmpty(output))File.WriteAllText(output,JsonSerializer.Serialize(packets,new JsonSerializerOptions {WriteIndented=true}));
    }

    [Fact]
    public async Task PendingReplayReloadAndStaleGenerationCannotSpendTwice()
    {
        using var h=await FeatureHarness.CreateAsync("rewrite-replay");var p=Target(h);var coin=Coin(h,6001);
        var request=Request(p);await Rewrite(h,request);string pending=Fields(p);int money=h.Player.GetMoney(2);
        h.Module.FindFeature<WeaponPartsRefitFeature>()!.RewriteDraw=_=>throw new Exception("Pending requests must not reroll");
        await Rewrite(h,request);Assert.False(Reply(h).ContainsKey("nError"));Assert.Equal(pending,Fields(p));Assert.Equal(money,h.Player.GetMoney(2));Assert.Equal(6u,coin.Count);
        var restored=h.Module.Store.Load(h.Player.Account)!;h.Session.Tag=restored;
        await Rewrite(h,request);Assert.False(Reply(h).ContainsKey("nError"));Assert.Equal(6u,restored.Items.Single(i=>i.Guid==6001).Count);
        var target=restored.Items.Single(i=>i.Guid==5001);await Choose(h,target,false);
        byte[] disk=File.ReadAllBytes(PathOf(h));await Choose(h,target,false);Assert.False(Reply(h).ContainsKey("nError"));Assert.Equal(disk,File.ReadAllBytes(PathOf(h)));
        await Choose(h,target,true);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());
        await Rewrite(h,request);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());Assert.Equal(disk,File.ReadAllBytes(PathOf(h)));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task SpecialCapRequiresSpecialThenAttributesAndBothChoicesAreReplaySafe(bool useSpecial)
    {
        using var h=await FeatureHarness.CreateAsync("rewrite-special-"+useSpecial);var p=Target(h);Coin(h,6001);
        var old=Decode(p) with {Special=13,SpecialProgress=90};var fields=old.Encode();p.Attrs=fields.Attributes;p.Skills=fields.Skills;
        h.Module.FindFeature<WeaponPartsRefitFeature>()!.RewriteDraw=_=>0;
        await Rewrite(h,Request(p));Assert.True(Reply(h)["hasSp"]!.GetValue<bool>());
        Assert.Equal(12,Decode(p).PendingSpecial);Assert.Equal(0,Decode(p).SpecialProgress);
        await Choose(h,p,true);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());
        await Choose(h,p,useSpecial,2);Assert.False(Reply(h).ContainsKey("nError"));Assert.Equal(0,Decode(p).PendingSpecial);Assert.Equal(useSpecial?12:13,Decode(p).Special);
        string afterSpecial=Fields(p);await Choose(h,p,useSpecial,2);Assert.Equal(afterSpecial,Fields(p));
        await Choose(h,p,!useSpecial,2);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());
        await Choose(h,p,true);Assert.False(Reply(h).ContainsKey("nError"));Assert.Equal("complete",Entry(h,p)["stage"]!.GetValue<string>());
        Assert.Equal(480000,h.Player.GetMoney(2));
    }

    [Fact]
    public async Task MixedPurpleGoldMaterialsAndCoinsMatchTheClientPointAndProgressCalculation()
    {
        using var h=await FeatureHarness.CreateAsync("rewrite-mixed-points");var p=Target(h);Material(h,6001,3);Material(h,6002,4);Coin(h,6003,1,3);Coin(h,6004,1,4);
        var old=Decode(p) with {SpecialProgress=20};var fields=old.Encode();p.Attrs=fields.Attributes;p.Skills=fields.Skills;
        await Rewrite(h,Request(p,sr:1,ssr:1,materials:new uint[] {6001,6002}));Assert.False(Reply(h).ContainsKey("nError"));
        Assert.Equal(42,Decode(p).SpecialProgress);Assert.DoesNotContain(h.Player.Items,i=>i.Guid>=6001 && i.Guid<=6004);
    }

    [Fact]
    public async Task LoginPublishesRevisionAndOldChoiceCannotResolveTheNextGeneration()
    {
        using var h=await FeatureHarness.CreateAsync("rewrite-revision-sync");var p=Target(h);Coin(h,6001,12);
        await Rewrite(h,Request(p));await Choose(h,p,false);
        h.Module.RunLoginHooksForTest(h.Session,h.Player);
        var sync=h.Outbound.Select(o=>JsonNode.Parse(o.Json)!["tbParam"]).OfType<JsonObject>().Single(o=>o["syncOnly"]?.GetValue<bool>()==true);
        Assert.Equal(1,sync["versions"]!["5001"]!.GetValue<int>());
        await Rewrite(h,Request(p,version:1));Assert.Equal(2,Reply(h)["nCandidateVersion"]!.GetValue<int>());string next=Fields(p);
        await Choose(h,p,true,version:1);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());Assert.Equal(next,Fields(p));
        await Rewrite(h,Request(p));Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());Assert.Equal(next,Fields(p));
        await Choose(h,p,true,version:2);Assert.False(Reply(h).ContainsKey("nError"));Assert.Equal(460000,h.Player.GetMoney(2));
    }

    [Fact]
    public async Task EquippedMaterialsAreDetachedFromEveryWeaponWithoutChangingOtherSlots()
    {
        using var h=await FeatureHarness.CreateAsync("rewrite-consume-equipped");var p=Target(h);var a=Material(h,6001);Material(h,6002);Material(h,6003);
        var w=new Item {Guid=7001,Genre=2,Count=1,Inlay=new() {Barrel=6001,Ammo=8888,Sight=6002,Grip=6003}};
        var stale=new Item {Guid=7002,Genre=2,Count=1,Inlay=new() {Ammo=6001}};a.OwnGuid=7001;
        h.Player.Items.AddRange(new[] {w,stale});await Rewrite(h,Request(p,ssr:0,materials:new uint[] {6001,6002,6003}));
        Assert.False(Reply(h).ContainsKey("nError"));Assert.Equal(0u,w.Inlay.Barrel);Assert.Equal(8888u,w.Inlay.Ammo);Assert.Equal(0u,w.Inlay.Sight);Assert.Equal(0u,w.Inlay.Grip);Assert.Equal(0u,stale.Inlay.Ammo);
        Assert.DoesNotContain(h.Player.Items,i=>i.Guid is 6001 or 6002 or 6003);Assert.Equal(30,Decode(p).SpecialProgress);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task GenerationSaveFailureRestoresFieldsItemsStackCountsLinksMoneyAndExtraIdentity(bool existing)
    {
        using var h=await FeatureHarness.CreateAsync("rewrite-save-rollback-"+existing);var p=Target(h);Material(h,6001);var coin=Coin(h,6002,count:2);
        var w=new Item {Guid=7001,Genre=2,Count=1,Inlay=new() {Barrel=6001,Ammo=8888}};h.Player.Items.Add(w);var link=w.Inlay;
        var oldNode=new JsonObject();if(existing)h.Player.Extra[WeaponPartsRefitFeature.RewriteKey]=oldNode;
        var items=h.Player.Items.ToArray();var attrs=p.Attrs;var skills=p.Skills;h.Module.Store.SaveRequired(h.Player);byte[] disk=File.ReadAllBytes(PathOf(h));
        Directory.CreateDirectory(PathOf(h)+".tmp");
        try
        {
            await Rewrite(h,Request(p,ssr:2,materials:new uint[] {6001}));
            Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());Assert.Same(attrs,p.Attrs);Assert.Same(skills,p.Skills);Assert.Equal(items,h.Player.Items);
            Assert.Equal(2u,coin.Count);Assert.Same(link,w.Inlay);Assert.Equal(6001u,w.Inlay.Barrel);Assert.Equal(8888u,w.Inlay.Ammo);Assert.Equal(500000,h.Player.GetMoney(2));
            if(existing)Assert.Same(oldNode,h.Player.Extra[WeaponPartsRefitFeature.RewriteKey]);else Assert.False(h.Player.Extra.ContainsKey(WeaponPartsRefitFeature.RewriteKey));
            Assert.Equal(disk,File.ReadAllBytes(PathOf(h)));
        }
        finally{Directory.Delete(PathOf(h)+".tmp");}
    }

    [Theory]
    [InlineData(2)] [InlineData(3)]
    public async Task FailedChoiceSaveKeepsCandidateAndExactExtraNode(int type)
    {
        using var h=await FeatureHarness.CreateAsync("rewrite-choice-rollback-"+type);var p=Target(h);Coin(h,6001);
        if(type==2){var d=Decode(p) with {SpecialProgress=90};var f=d.Encode();p.Attrs=f.Attributes;p.Skills=f.Skills;}
        await Rewrite(h,Request(p));var attrs=p.Attrs;var skills=p.Skills;var extra=h.Player.Extra[WeaponPartsRefitFeature.RewriteKey];byte[] disk=File.ReadAllBytes(PathOf(h));
        Directory.CreateDirectory(PathOf(h)+".tmp");
        try
        {
            await Choose(h,p,true,type);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());Assert.Same(attrs,p.Attrs);Assert.Same(skills,p.Skills);
            Assert.Same(extra,h.Player.Extra[WeaponPartsRefitFeature.RewriteKey]);Assert.Equal(disk,File.ReadAllBytes(PathOf(h)));
        }
        finally{Directory.Delete(PathOf(h)+".tmp");}
        await Choose(h,p,true,type);Assert.False(Reply(h).ContainsKey("nError"));
    }

    [Theory]
    [InlineData("self")] [InlineData("duplicate")] [InlineData("locked")] [InlineData("pending-material")]
    [InlineData("short")] [InlineData("money")] [InlineData("locked-coin")] [InlineData("unknown-template")]
    [InlineData("bad-marker")] [InlineData("legacy-pending")] [InlineData("duplicate-guid")] [InlineData("bad-draw")]
    public async Task InvalidResourcesOrStateLeaveInventoryAndDiskUnchanged(string scenario)
    {
        using var h=await FeatureHarness.CreateAsync("rewrite-invalid-"+scenario);var p=Target(h);var coin=Coin(h,6001);var material=Material(h,6002);
        var req=Request(p);
        switch(scenario)
        {
            case "self":req["ItemGuids"]=new JsonArray(p.Guid);break;
            case "duplicate":req["ItemGuids"]=new JsonArray(6002,6002);break;
            case "locked":material.LockOn=1;req["ItemGuids"]=new JsonArray(6002);break;
            case "pending-material":material.Skills.Add(new() {SkillType=8,SkillId=1,SkillLevel=3});req["ItemGuids"]=new JsonArray(6002);break;
            case "short":req["ssrCoinNum"]=2;break;
            case "money":h.Player.SetMoney(2,19999);break;
            case "locked-coin":coin.LockOn=1;break;
            case "unknown-template":p.Particular=999;break;
            case "bad-marker":h.Player.Extra[WeaponPartsRefitFeature.RewriteKey]=new JsonArray();break;
            case "legacy-pending":h.Player.Extra[WeaponPartsRefitFeature.ExtraKey]=new JsonObject {["pending"]=new JsonArray(new JsonObject {["guid"]=p.Guid})};break;
            case "duplicate-guid":h.Player.Items.Add(new() {Guid=6001,Genre=9,Count=1});break;
            case "bad-draw":h.Module.FindFeature<WeaponPartsRefitFeature>()!.RewriteDraw=n=>n;break;
        }
        string fields=Fields(p);var items=h.Player.Items.ToArray();uint count=coin.Count;int money=h.Player.GetMoney(2);
        h.Module.Store.SaveRequired(h.Player);byte[] disk=File.ReadAllBytes(PathOf(h));
        await Rewrite(h,req);Assert.Equal(1,Reply(h)["nError"]!.GetValue<int>());Assert.Equal(fields,Fields(p));
        Assert.Equal(items,h.Player.Items);Assert.Equal(count,coin.Count);Assert.Equal(money,h.Player.GetMoney(2));Assert.Equal(disk,File.ReadAllBytes(PathOf(h)));
    }
}
