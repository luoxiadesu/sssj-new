using System.Text.Json.Nodes;
using SssjServer.Game.Config;
using SssjServer.Game.Handlers;
using Xunit;

namespace SssjServer.Game.Tests;

// Previous successful-operation tests asserted the wrong Attrs[3..5] affix model.
// These are availability guards; they do not validate a restored refit workflow.
public class WeaponPartsRefitFeatureTests
{
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task AllFourGeneratorsRejectWithoutChargesCandidatesOrFieldChanges(int operation)
    {
        using var h = await FeatureHarness.CreateAsync("part-refit-guard-" + operation);
        var part = new Item { Guid=5001, Genre=4, Detail=1, Particular=1, Level=4, Count=1,
            Attrs=new() { new() { AType=1, AValue=1500 } },
            Skills=new() { new() { SkillType=7, SkillId=1, SkillLevel=5 }, new() { SkillType=9 } } };
        h.Player.Items.Add(part);
        h.Player.Items.Add(new() { Guid=5002, Genre=4, Detail=1, Particular=1, Level=3, Count=1 });
        h.Player.AddMoney(2, 999999);
        h.Module.Store.SaveRequired(h.Player);
        var path=Path.Combine(h.Module.Store.DirectoryPath,h.Player.Account+".player.json");
        byte[] disk=File.ReadAllBytes(path); var attrs=part.Attrs; var skills=part.Skills;
        long money=h.Player.GetMoney(2); var extra=System.Text.Json.JsonSerializer.Serialize(h.Player.Extra);
        h.PushedPf.Clear();
        await h.DispatchLuaCallAsync(351, new JsonObject { ["partGuid"]=5001, ["ItemGuids"]=new JsonArray(5002), ["nType"]=operation }.ToJsonString());
        var reply=JsonNode.Parse(h.LastOutbound.Json)!["tbParam"]!;
        Assert.Equal(1,reply["nError"]!.GetValue<int>()); Assert.False(reply["hasSp"]!.GetValue<bool>());
        Assert.Equal(5001,reply["partGuid"]!.GetValue<int>());
        Assert.Same(attrs,part.Attrs); Assert.Same(skills,part.Skills); Assert.Equal(money,h.Player.GetMoney(2));
        Assert.Contains(h.Player.Items,i=>i.Guid==5002); Assert.Equal(extra,System.Text.Json.JsonSerializer.Serialize(h.Player.Extra));
        Assert.Empty(h.PushedPf); Assert.Equal(disk,File.ReadAllBytes(path));
    }
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task LegacyPendingIsPreservedAndCannotBeAppliedAsAnAttribute(bool chooseNew)
    {
        using var h=await FeatureHarness.CreateAsync("part-save-guard-"+chooseNew);
        var part=new Item { Guid=5001,Genre=4,Count=1 }; h.Player.Items.Add(part);
        var pending=new JsonObject { ["pending"]=new JsonArray(new JsonObject { ["guid"]=5001,["affix"]=22,["op"]=1 }) };
        h.Player.Extra[WeaponPartsRefitFeature.ExtraKey]=pending;
        var attrs=part.Attrs; var skills=part.Skills;
        await h.DispatchLuaCallAsync(352,new JsonObject { ["guid"]=5001,["bNew"]=chooseNew,["nType"]=1 }.ToJsonString());
        var reply=JsonNode.Parse(h.LastOutbound.Json)!["tbParam"]!;
        Assert.Equal(1,reply["nError"]!.GetValue<int>()); Assert.Equal(chooseNew,reply["bNew"]!.GetValue<bool>());
        Assert.Same(attrs,part.Attrs); Assert.Same(skills,part.Skills);
        Assert.Same(pending,h.Player.Extra[WeaponPartsRefitFeature.ExtraKey]);
    }
    [Theory]
    [InlineData(351,"[]")] [InlineData(351,"null")] [InlineData(352,"[]")] [InlineData(352,"null")]
    public async Task MalformedRequestsStillReceiveExplicitError(int command,string parameter)
    {
        using var h=await FeatureHarness.CreateAsync("part-invalid-"+command+parameter.Length);
        await h.DispatchLuaCallAsync(command,parameter);
        Assert.Equal(1,JsonNode.Parse(h.LastOutbound.Json)!["tbParam"]!["nError"]!.GetValue<int>());
    }
    // ================= 配置表 =================

    /// <summary>★ 点数是「低 16 位原生 / 高 16 位充能」的复合编码（必须按位读写）。</summary>
    [Theory]
    [InlineData(3, 0)]
    [InlineData(10, 5)]
    [InlineData(0, 7)]
    public void 点数编码往返(int org, int charge)
    {
        int v = PartsRefitTable.MakePoint(org, charge);
        var (o, c) = PartsRefitTable.SplitPoint(v);
        Assert.Equal(org, o);
        Assert.Equal(charge, c);
        Assert.Equal(org + charge, PartsRefitTable.TotalPoint(v));
    }

    /// <summary>
    /// ★ 真实表探针：覆写规则 8 条（4 类型 × 2 星级）、词缀池 22 条。
    /// ★★ 同表两列分隔符不同：<c>ItemNum</c> 逗号、<c>ActiveItem</c> 短横五元组。
    /// </summary>
    [Fact]
    public void 真实配置表结构()
    {
        var t = PartsRefitTable.Load(TestPaths.SettingDir);

        Assert.True(t.OverwriteCount >= 4, $"覆写规则只有 {t.OverwriteCount} 条");
        Assert.True(t.AffixCount >= 20, $"词缀池只有 {t.AffixCount} 条");

        var rule = t.Overwrite(1, 3);
        Assert.NotNull(rule);
        Assert.True(rule!.ItemNum.Count >= 3, "ItemNum 应是 [总,紫,金] 三段（逗号分隔）");
        Assert.True(rule.CurrencyNum > 0);
        // ★ ActiveItem 是短横五元组 G-D-P-L-N
        Assert.True(rule.ActiveItem.Count >= 4,
            $"ActiveItem 解析出 {rule.ActiveItem.Count} 段 —— 分隔符用错了？（应是短横）");

        // 词缀四档激活点数
        var affix = t.AllAffixes.First();
        Assert.True(affix.LevelPoints.Count >= 1);
        Assert.Equal(0, affix.LevelOf(999)); // Outside every native closed range.
        Assert.Equal(0, affix.LevelOf(0));
    }

    /// <summary>★ 两种分隔符各自解析正确（混用会静默得到空数组）。</summary>
    [Fact]
    public void 两种分隔符不能混用()
    {
        Assert.Equal(new[] { 30, 10, 20 }, PartsRefitTable.ParseCommaInts("[30,10,20]"));
        Assert.Equal(new[] { 7, 5, 1, 4, 1 }, PartsRefitTable.ParseDashInts("[7-5-1-4-1]"));
        // ★ 用错分隔符 ⇒ 整段解析不出来（int.TryParse("7-5-1-4-1") 失败）⇒ **空列表**。
        //   这正是 AGENTS.md §5 说的「混用解析器不抛不报错、只静默得到空数组」的形状。
        Assert.Empty(PartsRefitTable.ParseCommaInts("7-5-1-4-1"));
    }

    /// <summary>装配后能取到本域，且命令号正确。</summary>
    [Fact]
    public async Task 装配()
    {
        var h = await FeatureHarness.CreateAsync(nameof(装配));

        Assert.NotNull(h.Module.FindFeature<WeaponPartsRefitFeature>());
        Assert.Equal(new[] { 351, 352 }, WeaponPartsRefitFeature.HandledCmds);
    }
}
