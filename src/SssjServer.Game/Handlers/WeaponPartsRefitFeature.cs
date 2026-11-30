using System.Text.Json.Nodes;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

/// <summary>
/// Native parts use MiniSkill 7/8/9 for affixes. Attribute slots 3..5 hold pending
/// base attributes, never affix IDs. The former placeholder generator violated
/// this representation. Attribute rewrite now uses validated materials and native
/// candidates with atomic persistence. Affix overwrite, activation and charge use
/// explicit local random policy with the original configured costs.
/// </summary>
public sealed partial class WeaponPartsRefitFeature : IGameFeature
{
    public const int CmdOverwrite = 351;
    public const int CmdSave = 352;
    public const uint PartsGenre = 4;
    public const string ExtraKey = "partsrefit";
    private GameFeatureContext _ctx = null!;
    public string Name => "零件改造（覆写、激活、充能、属性改写）";
    internal static IReadOnlyList<int> HandledCmds { get; } = new[] { CmdOverwrite, CmdSave };
    public void Install(GameFeatureContext ctx)
    {
        _ctx = ctx;
        ctx.PartsRefit = this;
        InstallRewrite(ctx);
        ctx.MapLuaCall(CmdOverwrite, OnRewrite);
        ctx.MapLuaCall(CmdSave, OnRewriteSave);
    }
    private Task OnUnavailable(SssjServer.Core.ClientSession session, int cmd, JsonNode? param)
    {
        if (session.Tag is not Player) return Task.CompletedTask;
        var reply = param is JsonObject o ? (JsonObject)o.DeepClone() : new JsonObject();
        reply["nError"] = 1;
        reply["nReason"] = "part_refit_model_unavailable";
        if (cmd == CmdOverwrite) { reply["hasSp"] = false; reply["id"] = 0; }
        _ctx.LuaCalls.CallClient(session, cmd, reply);
        return Task.CompletedTask;
    }

    private (Item Item, WeaponPartTable.Row Rule, WeaponPartData Data) GmPart(Player player, uint guid)
    {
        if (guid == 0 || Instance(player, guid, PartsGenre) is not { } part || _parts.Get(part) is not { } rule ||
            !WeaponPartData.TryDecode(part, rule, out var data) || data is null || !Current(data, rule))
            throw new ArgumentException("没有找到支持改造的已拥有零件。");
        return (part, rule, data);
    }

    internal string GmDescribePart(Player player, uint guid)
    {
        var (_, rule, data) = GmPart(player, guid);
        string current = string.Join("、", data.Original.Select(a => $"{a.Id}（{a.OriginalPoint}+{a.ChargePoint} 点）"));
        string special = data.Special > 1 ? data.Special.ToString() : "无";
        return $"当前普通词条：{current}\n可选编号：{string.Join("、", rule.NormalPool)}（{rule.MinimumPoint}–{rule.MaximumPoint} 点）\n" +
            $"当前特殊词条：{special}\n可选编号：{string.Join("、", rule.SpecialPool)}（0 为保留）";
    }

    internal string GmSetPart(Player player, GmUnlockReport report, uint guid, int first, int firstPoints,
        int second, int secondPoints, int special)
    {
        var (part, rule, data) = GmPart(player, guid);
        if (!NoCandidates(data) || WeaponPartInitialization.LegacyPending(player, guid) ||
            !State(player, guid, out _, out var record) || record is not null && record["stage"]?.ToString() != "complete")
            throw new ArgumentException("这件零件还有未确认的改造结果，请先处理。");
        bool Valid(int id, int points) => rule.NormalPool.Contains(id) && points >= rule.MinimumPoint && points <= rule.MaximumPoint;
        if (!Valid(first, firstPoints) || second != 0 && (second == first || !Valid(second, secondPoints)) ||
            second == 0 && secondPoints != 0 || special != 0 && !rule.SpecialPool.Contains(special))
            throw new ArgumentException("词条编号或点数超出该零件配置。请先用「查看当前零件可选词条」。");
        WeaponPartAffix[] affixes = second == 0 ? [new(first, firstPoints, 0)] : [new(first, firstPoints, 0), new(second, secondPoints, 0)];
        var next = data with { Original = affixes, Special = special == 0 ? data.Special : special };
        (part.Attrs, part.Skills) = next.Encode();
        report.NoteItem(part);
        return $"已保存 {affixes.Length} 条普通词条。重新打开零件详情可查看。";
    }
}
