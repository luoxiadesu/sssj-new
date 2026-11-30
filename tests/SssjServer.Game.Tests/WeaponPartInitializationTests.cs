using System.Text.Json;
using System.Text.Json.Nodes;
using SssjServer.Game.Config;
using SssjServer.Game.Handlers;
using Xunit;

namespace SssjServer.Game.Tests;

public class WeaponPartInitializationTests
{
    private static WeaponPartInitialization Service() => new(WeaponPartTable.Load(TestPaths.SettingDir));
    private static Item Part(uint guid=9001, uint detail=1, uint rarity=4) => new()
    { Guid=guid, Genre=4, Detail=detail, Particular=1, Level=rarity, Count=1 };
    private static string Snapshot(Item item) => JsonSerializer.Serialize(item);
    private static string PathOf(FeatureHarness h) => Path.Combine(h.Module.Store.DirectoryPath,h.Player.Account+".player.json");

    [Fact]
    public void AllEightTemplatesAtBothBoundsProduceNativePackets()
    {
        var svc=Service(); Assert.Equal(8,svc.Table.Count); Assert.Equal(64,svc.Table.SourceHash.Length);
        var packets=new List<object>(); var player=new Player("part-native-fixture",1);
        foreach (uint rarity in new uint[] {3,4}) foreach (uint detail in new uint[] {1,2,3,4}) foreach (bool maximum in new[] {false,true})
        {
            var item=Part(9001,detail,rarity); var row=svc.Table.Get(item)!;
            svc.DrawOverride=n=>maximum?n-1:0;
            var data=svc.Generate(player,item,row); var encoded=data.Encode(); item.Attrs=encoded.Attributes; item.Skills=encoded.Skills;
            for (int i=0;i<3;i++)
            { Assert.Equal(row.Attributes[i].Type,item.Attrs[i].AType); Assert.Equal(maximum?row.Attributes[i].Maximum:row.Attributes[i].Minimum,item.Attrs[i].AValue); }
            var affix=Assert.Single(data.Original);
            Assert.Equal(maximum?row.NormalPool.Last():row.NormalPool.First(),affix.Id);
            Assert.Equal(maximum?row.MaximumPoint:row.MinimumPoint,affix.OriginalPoint); Assert.Equal(0,affix.ChargePoint);
            Assert.True(WeaponPartData.TryDecode(item,row,out var decoded)); Assert.Equal(Snapshot(item),EncodeSnapshot(decoded!,item));
            var packet=GameNotify.BuildItemInfo(item);
            Assert.Equal(6,packet.Attrlist.Count); Assert.Equal(2,packet.Skillinfo.Count); Assert.Equal(9,packet.Skillinfo[1].Skilltype);
            packets.Add(new {detail,rarity,maximum,skills=packet.Skillinfo.Select(s=>new long[] {s.Skilltype,s.Skillid,s.Skilllevel}).ToArray(),
                attrs=packet.Attrlist.Select(a=>new long[] {a.Atype,a.Avalue}).ToArray()});
        }
        string? fixture=Environment.GetEnvironmentVariable("SSSJ_PART_PACKET_FIXTURE");
        if (!string.IsNullOrEmpty(fixture)) File.WriteAllText(fixture,JsonSerializer.Serialize(packets,new JsonSerializerOptions {WriteIndented=true}));
    }
    private static string EncodeSnapshot(WeaponPartData data,Item template)
    {
        var encoded=data.Encode(); var copy=Part(template.Guid,template.Detail,template.Level); copy.Attrs=encoded.Attributes; copy.Skills=encoded.Skills;
        return Snapshot(copy);
    }

    [Fact]
    public void GenerationIsStableAcrossServicesAndUsesPerInstanceSeed()
    {
        var a=Service(); var b=Service(); var p=new Player("same-account",1); var item=Part();
        string Draw(WeaponPartInitialization s,Item i)=>EncodeSnapshot(s.Generate(p,i,s.Table.Get(i)!),i);
        Assert.Equal(Draw(a,item),Draw(b,item));
        var variants=Enumerable.Range(1,20).Select(i=>Draw(a,Part((uint)i))).ToArray();
        Assert.Equal(20,variants.Distinct().Count());
    }

    [Fact]
    public void RewardGrantInitializesEachPartBeforeReturningAndDoesNotStackInstances()
    {
        var p=new Player("part-rewards",1); var svc=Service();
        var rewards=new RewardService(ItemBaseTable.Load(TestPaths.SettingDir),new Random(7)) { WeaponParts=svc };
        rewards.Grant(p,new[] {new[] {4,1,1,4,2}},RewardSource.Extra);
        var parts=p.Items.Where(i=>i.Genre==4).ToArray(); Assert.Equal(2,parts.Length);
        Assert.Equal(2,parts.Select(i=>i.Guid).Distinct().Count());
        foreach (var part in parts)
        { Assert.Equal(1u,part.Count); Assert.True(WeaponPartData.TryDecode(part,svc.Table.Get(part)!,out var data)); Assert.Single(data!.Original); Assert.Equal(3,data.Attributes.Count); }
        Assert.Equal(2,p.Extra[WeaponPartInitialization.ExtraKey]!.AsObject().Count);
        string before=Snapshot(parts[0]); Assert.False(svc.InitializeReward(p,parts[0])); Assert.Equal(before,Snapshot(parts[0]));
    }

    [Fact]
    public async Task PrepareSavesOnceAndDoesNotRerollAfterReloadOrRepeat()
    {
        using var h=await FeatureHarness.CreateAsync("part-prepare-once"); var svc=Service(); var a=Part(); var b=Part(9002,4,3);
        h.Player.Items.AddRange(new[] {a,b}); svc.Prepare(h.Player,h.Module.Store);
        Assert.Single(a.Skills,s=>s.SkillType==7); Assert.Single(b.Skills,s=>s.SkillType==7);
        byte[] saved=File.ReadAllBytes(PathOf(h)); string before=Snapshot(a);
        svc.DrawOverride=_=>throw new Exception("Repeated initialization is forbidden"); svc.Prepare(h.Player,h.Module.Store);
        Assert.Equal(saved,File.ReadAllBytes(PathOf(h))); Assert.Equal(before,Snapshot(a));
        var restored=h.Module.Store.Load(h.Player.Account)!; svc.Prepare(restored,h.Module.Store);
        Assert.Equal(saved,File.ReadAllBytes(PathOf(h)));
        Assert.Equal(before,Snapshot(restored.Items.Single(i=>i.Guid==a.Guid)));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task FailedSaveRestoresEveryListReferenceAndOriginalMarkerNode(bool existed)
    {
        using var h=await FeatureHarness.CreateAsync("part-prepare-rollback-"+existed); var svc=Service();
        var a=Part(); var b=Part(9002); h.Player.Items.AddRange(new[] {a,b});
        var old=new JsonObject { ["old"]=new JsonObject { ["policy"]="preserved" } };
        if(existed) h.Player.Extra[WeaponPartInitialization.ExtraKey]=old;
        var aAttrs=a.Attrs; var aSkills=a.Skills; var bAttrs=b.Attrs; var bSkills=b.Skills;
        h.Module.Store.SaveRequired(h.Player); byte[] saved=File.ReadAllBytes(PathOf(h));
        Directory.CreateDirectory(PathOf(h)+".tmp");
        try
        {
            svc.Prepare(h.Player,h.Module.Store);
            Assert.Same(aAttrs,a.Attrs); Assert.Same(aSkills,a.Skills); Assert.Same(bAttrs,b.Attrs); Assert.Same(bSkills,b.Skills);
            if(existed) Assert.Same(old,h.Player.Extra[WeaponPartInitialization.ExtraKey]); else Assert.False(h.Player.Extra.ContainsKey(WeaponPartInitialization.ExtraKey));
            Assert.Equal(saved,File.ReadAllBytes(PathOf(h)));
        }
        finally { Directory.Delete(PathOf(h)+".tmp"); }
        svc.Prepare(h.Player,h.Module.Store); Assert.Single(a.Skills,s=>s.SkillType==7);
    }

    [Fact]
    public async Task SecondPartGenerationFailureDoesNotMutateTheFirstPartOrSave()
    {
        using var h=await FeatureHarness.CreateAsync("part-staging-rollback"); var svc=Service(); var a=Part(); var b=Part(9002);
        h.Player.Items.AddRange(new[] {a,b}); var old=a.Attrs; int draws=0;
        byte[] disk=File.ReadAllBytes(PathOf(h));
        svc.DrawOverride=n=>++draws>5?n:0;
        svc.Prepare(h.Player,h.Module.Store);
        Assert.Same(old,a.Attrs); Assert.Empty(a.Skills); Assert.Empty(b.Skills);
        Assert.False(h.Player.Extra.ContainsKey(WeaponPartInitialization.ExtraKey)); Assert.Equal(disk,File.ReadAllBytes(PathOf(h)));
    }

    [Theory]
    [InlineData("attribute")] [InlineData("pending-attribute")] [InlineData("skill7")] [InlineData("skill8")]
    [InlineData("skill9")] [InlineData("unknown-template")] [InlineData("stack")] [InlineData("duplicate")]
    [InlineData("marked")] [InlineData("bad-marker")] [InlineData("legacy-pending")] [InlineData("bad-pending")] [InlineData("oversized-attrs")]
    public async Task ExistingOrAmbiguousDataIsNeverOverwritten(string kind)
    {
        using var h=await FeatureHarness.CreateAsync("part-skip-"+kind); var svc=Service(); var p=Part(); h.Player.Items.Add(p);
        switch(kind)
        {
            case "attribute": p.Attrs.Add(new() {AType=1,AValue=1500}); break;
            case "pending-attribute": p.Attrs=Enumerable.Range(0,6).Select(_=>new ItemAttr()).ToList(); p.Attrs[3].AType=4; break;
            case "skill7": p.Skills.Add(new() {SkillType=7,SkillId=1,SkillLevel=3}); break;
            case "skill8": p.Skills.Add(new() {SkillType=8,SkillId=1,SkillLevel=3}); break;
            case "skill9": p.Skills.Add(new() {SkillType=9}); break;
            case "unknown-template": p.Particular=999; break;
            case "stack": p.Count=2; break;
            case "duplicate": h.Player.Items.Add(Part()); break;
            case "marked": h.Player.Extra[WeaponPartInitialization.ExtraKey]=new JsonObject {[p.Guid.ToString()]=new JsonObject()}; break;
            case "bad-marker": h.Player.Extra[WeaponPartInitialization.ExtraKey]=new JsonArray(); break;
            case "legacy-pending": h.Player.Extra[WeaponPartsRefitFeature.ExtraKey]=new JsonObject {["pending"]=new JsonArray(new JsonObject {["guid"]=p.Guid})}; break;
            case "bad-pending": h.Player.Extra[WeaponPartsRefitFeature.ExtraKey]=new JsonArray(); break;
            case "oversized-attrs": p.Attrs=Enumerable.Range(0,7).Select(_=>new ItemAttr()).ToList(); break;
        }
        string before=Snapshot(p); string extra=JsonSerializer.Serialize(h.Player.Extra); byte[] disk=File.ReadAllBytes(PathOf(h));
        svc.Prepare(h.Player,h.Module.Store);
        Assert.Equal(before,Snapshot(p)); Assert.Equal(extra,JsonSerializer.Serialize(h.Player.Extra)); Assert.Equal(disk,File.ReadAllBytes(PathOf(h)));
    }

    [Fact]
    public async Task InstalledFeaturePreparesPartsBeforeTheLoginInventoryIsBuilt()
    {
        using var h=await FeatureHarness.CreateAsync("part-installed-hook"); var p=Part(); h.Player.Items.Add(p);
        h.Module.RunPrepareHooksForTest(h.Session,h.Player);
        var packet=GameNotify.BuildItemInfo(p);
        Assert.Equal(3,packet.Attrlist.Count(a=>a.Atype!=0)); Assert.Single(packet.Skillinfo,s=>s.Skilltype==7);
        Assert.True(h.Module.Store.Load(h.Player.Account)!.Extra.ContainsKey(WeaponPartInitialization.ExtraKey));
    }

    [Fact]
    public async Task OptionalRealSaveCopyPreviewChangesOnlyEligiblePartsAndTheInitializationMarker()
    {
        // Export is opt-in and reads a copied save; it never loads or writes the live data directory.
        string? source=Environment.GetEnvironmentVariable("SSSJ_PART_SAVE_PREVIEW");
        if (string.IsNullOrEmpty(source)) return;
        using var h=await FeatureHarness.CreateAsync("part-copied-save-preview");
        byte[] original=File.ReadAllBytes(source);
        var p=JsonSerializer.Deserialize<SssjServer.Game.PlayerStore.PlayerDto>(original,PlayerStore.JsonOptions)!.ToPlayer();
        string before=JsonSerializer.Serialize(PlayerStore.PlayerDto.FromPlayer(p),PlayerStore.JsonOptions);
        var eligible=p.Items.Where(i=>i.Genre==4 && i.Count==1 && i.Attrs.All(a=>a.AType==0 && a.AValue==0) && i.Skills.Count==0).ToArray();
        Assert.Equal(30,eligible.Length); Service().Prepare(p,h.Module.Store);
        var restored=h.Module.Store.Load(p.Account)!; var preview=new List<object>();
        foreach(var part in eligible)
        {
            Assert.True(WeaponPartData.TryDecode(part,Service().Table.Get(part)!,out _));
            Assert.Single(part.Skills,s=>s.SkillType==7);
            Assert.Equal(Snapshot(part),Snapshot(restored.Items.Single(i=>i.Guid==part.Guid)));
            preview.Add(new {part.Guid,part.Detail,part.Particular,part.Level,part.Attrs,part.Skills});
        }
        var baseline=JsonNode.Parse(before)!.AsObject(); var after=JsonSerializer.SerializeToNode(PlayerStore.PlayerDto.FromPlayer(p),PlayerStore.JsonOptions)!.AsObject();
        foreach(var array in new[] {baseline["Items"]!.AsArray(),after["Items"]!.AsArray()})
            foreach(var item in array.OfType<JsonObject>().Where(o=>eligible.Any(e=>e.Guid==o["Guid"]!.GetValue<uint>())))
            { item.Remove("Attrs");item.Remove("Skills"); }
        after["Extra"]!.AsObject().Remove(WeaponPartInitialization.ExtraKey);
        Assert.True(JsonNode.DeepEquals(baseline,after)); Assert.Equal(original,File.ReadAllBytes(source));
        File.WriteAllText(source+".preview.json",JsonSerializer.Serialize(new {initialized=eligible.Length,onlyPartFieldsAndMarkerChanged=true,
            sourceSha256=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original)).ToLowerInvariant(),preview},new JsonSerializerOptions {WriteIndented=true}));
    }

    [Fact]
    public void CodecPreservesSignedAttributesPackedPointsAndSpecialCandidatesWithoutAliasing()
    {
        var svc=Service(); var p=Part(); var data=svc.Generate(new Player("codec",1),p,svc.Table.Get(p)!);
        data=data with { PendingAttributes=new ItemAttr[] {new() {AType=1,AValue=-700},new(),new()},
            Original=new[] {new WeaponPartAffix(1,65535,65535)},Pending=new[] {new WeaponPartAffix(2,3,4)}, Special=12,PendingSpecial=22,SpecialProgress=100 };
        var encoded=data.Encode(); p.Attrs=encoded.Attributes; p.Skills=encoded.Skills;
        Assert.Equal(uint.MaxValue,p.Skills[0].SkillLevel); Assert.Equal(12u|(22u<<16),p.Skills[2].SkillId);
        Assert.True(WeaponPartData.TryDecode(p,svc.Table.Get(p)!,out var decoded));
        Assert.Equal(-700,decoded!.PendingAttributes[0].AValue); Assert.Equal(65535,decoded.Original[0].ChargePoint);
        Assert.Equal(22,decoded.PendingSpecial); decoded.Attributes[0].AValue=123;
        Assert.NotEqual(123,p.Attrs[0].AValue);
        p.Attrs[3].AType=22; Assert.False(WeaponPartData.TryDecode(p,svc.Table.Get(p)!,out _));
        Assert.Throws<InvalidDataException>(()=>(data with { PendingAttributes=p.Attrs.Skip(3).ToArray() }).Encode());
        Assert.Throws<InvalidDataException>(()=>new WeaponPartAffix(1,65536,0).Encode(7));
        Assert.Throws<InvalidDataException>(()=>new WeaponPartAffix(1,1,-1).Encode(8));
        Assert.Throws<InvalidDataException>(()=>new WeaponPartAffix(1,1,0).Encode(9));
    }
}
