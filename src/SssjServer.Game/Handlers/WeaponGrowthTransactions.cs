using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

public sealed partial class WeaponFeature
{
    private static bool GrowthGuid(JsonNode? node,out uint value)
    {value=0;return node is JsonValue v && v.TryGetValue<uint>(out value) && value>0;}
    private static Item? GrowthItem(Player player,uint guid)
    {var matches=player.Items.Where(i=>i.Guid==guid).Take(2).ToArray();return matches.Length==1?matches[0]:null;}
    private static bool MaterialPairs(JsonObject? param,out List<(uint Guid,int Count)> values)
    {
        values=new();if(param?["tbGuid"] is not JsonArray raw || raw.Count is <1 or >10000)return false;
        var seen=new HashSet<uint>();
        foreach(var node in raw)
        {
            if(node is not JsonArray pair || pair.Count!=2 || !GrowthGuid(pair[0],out uint guid)
                || pair[1] is not JsonValue countValue || !countValue.TryGetValue<int>(out int count) || count<=0 || !seen.Add(guid))return false;
            values.Add((guid,count));
        }
        return true;
    }
    private static bool GrowthSnapshot(JsonObject param,Item target)
    {
        // Legacy callers retain their established payload. Updated clients include the
        // complete observed growth state so stale/repeated fluid requests cannot spend again.
        string[] names={"nExpectedLevel","nExpectedExp","nExpectedBreak"};
        if(names.All(n=>!param.ContainsKey(n)))return true;
        uint[] expected={target.EnhanceLevel,target.EnhanceExp,target.BreakLevel};
        for(int i=0;i<names.Length;i++)
            if(param[names[i]] is not JsonValue v || !v.TryGetValue<uint>(out uint value) || value!=expected[i])return false;
        return true;
    }
    private static bool EquippedWeapon(Player p,Item w)=>w.OwnGuid!=0 || p.Formations.Any(f=>f.Slots.Any(s=>s.WeaponGuid==w.Guid));
    private bool ValidGrowth(Item w,WeaponTable.WeaponRow template)=>w.EnhanceLevel>=1 && w.EnhanceLevel<=_weapons.ExpMaxLevel
        && w.EnhanceExp<=int.MaxValue && w.BreakLevel<=_weapons.BreakNumFor(template.Rarity);
    private bool CommitGrowth(Player player,Action change)
    {
        using var mutation=new ActivityMutation(player);
        try {change();_ctx.Store.SaveRequired(player);mutation.Commit();return true;}
        catch(Exception e){Log.Warn($"Weapon growth transaction rolled back: {e.Message}");return false;}
    }
    private Task GrowthFailure(ClientSession session,int command,string reason="武器操作未完成，本次未消耗材料或晶币。")
    {_ctx.LuaCalls.CallClientFunction(session,Function,new JsonObject {["nCmd"]=command,["nError"]=1,["sError"]=reason});return Task.CompletedTask;}
    private static Item[] PartsToRelease(Player p,IEnumerable<Item> removed)
    {var ids=removed.Select(i=>i.Guid).ToHashSet();return p.Items.Where(i=>i.Genre==4 && ids.Contains(i.OwnGuid)).ToArray();}
    private Task StrongTransaction(ClientSession session,Player p,JsonObject? request)
    {
        if(request is null || !GrowthGuid(request["nGuid"],out uint guid) || FindWeapon(p,guid) is not {} target
            || target.Skills.Any(s=>s.SkillType==4) || _weapons.Find(target.Detail,target.Particular,target.Level) is not {} template
            || !ValidGrowth(target,template) || !GrowthSnapshot(request,target) || !MaterialPairs(request,out var pairs))return GrowthFailure(session,CmdStrong);
        long exp=0,gold=0;var consumed=new List<(Item Item,uint Count)>();
        foreach(var (id,count) in pairs)
        {
            if(id==guid || GrowthItem(p,id) is not {} item || item.Count<count || item.LockOn!=0 || item.OwnGuid!=0
                || item.Skills.Any(s=>s.SkillType==4))return GrowthFailure(session,CmdStrong);
            if(item.Genre==7 && item.Detail==3)
            {
                var row=_ctx.ItemTemplates.Get(item.Genre,item.Detail,item.Particular,item.Level);
                if(row is null || !int.TryParse(row.ExtParam1,out int gain) || gain<=0 || !int.TryParse(row.ExtParam2,out int price) || price<0)return GrowthFailure(session,CmdStrong);
                exp+=(long)gain*count;gold+=(long)price*count;
            }
            else if(item.Genre==2 && item.Count==1 && count==1 && !EquippedWeapon(p,item)
                && _weapons.Find(item.Detail,item.Particular,item.Level) is {} row && ValidGrowth(item,row))
            {exp+=_weapons.RarityExp(row.Rarity)+(long)Math.Floor(Math.Min(_weapons.SumExpBelow((int)item.EnhanceLevel)*0.3,150000));gold+=_weapons.RarityExp(row.Rarity);}
            else return GrowthFailure(session,CmdStrong);
            if(exp>int.MaxValue-(long)target.EnhanceExp || gold>int.MaxValue)return GrowthFailure(session,CmdStrong);
            consumed.Add((item,(uint)count));
        }
        if(exp<=0 || p.GetMoney(GoldMoneyId)<gold)return GrowthFailure(session,CmdStrong);
        var result=_weapons.DestLevel((int)target.EnhanceLevel,(int)target.EnhanceExp,(int)exp,_weapons.MaxLevel(template.Rarity,(int)target.BreakLevel));
        if(result.Level<1 || result.Exp<0)return GrowthFailure(session,CmdStrong);
        var removed=consumed.Where(x=>x.Item.Count==x.Count).Select(x=>x.Item).ToArray();var released=PartsToRelease(p,removed);
        if(!CommitGrowth(p,()=>
        {
            target.EnhanceLevel=(uint)result.Level;target.EnhanceExp=(uint)result.Exp;
            foreach(var (item,count) in consumed){item.Count-=count;if(item.Count==0)p.Items.Remove(item);}
            foreach(var part in released)part.OwnGuid=0;
            p.AddMoney(GoldMoneyId,-(int)gold);
        }))return GrowthFailure(session,CmdStrong,"保存失败，本次未消耗材料或晶币，请重试。");
        GameNotify.PushItemsRemoved(session,removed);GameNotify.PushItems(session,new[] {target}.Concat(consumed.Where(x=>x.Item.Count>0).Select(x=>x.Item)).Concat(released).ToArray());
        if(gold>0)GameNotify.PushMoney(session,p,GoldMoneyId);Ok(session,CmdStrong);return Task.CompletedTask;
    }
    private Task BreakTransaction(ClientSession session, Player player, JsonObject? request)
    {
        if (request is null || !GrowthGuid(request["nGuid"], out uint guid) || FindWeapon(player, guid) is not { } target
            || target.Skills.Any(s => s.SkillType == WeaponTable.SkillTypeRecast)
            || _weapons.Find(target.Detail, target.Particular, target.Level) is not { } template
            || !ValidGrowth(target, template) || !GrowthSnapshot(request, target)
            || !MaterialPairs(request, out var pairs))
            return GrowthFailure(session, CmdBreak);

        int maxBreaks = _weapons.BreakNumFor(template.Rarity);
        // The original breakthrough screen allows raising the cap at any valid weapon level.
        if (target.BreakLevel >= maxBreaks || _weapons.BreakCostFor(template.Rarity, (int)target.BreakLevel) is not { } cost
            || cost.CurrencyId <= 0 || cost.CurrencyCount < 0 || cost.BreakItem <= 0
            || pairs.Count != cost.BreakItem || player.GetMoney(cost.CurrencyId) < cost.CurrencyCount)
            return GrowthFailure(session, CmdBreak);

        var removed = new List<Item>(pairs.Count);
        foreach (var (id, count) in pairs)
        {
            if (id == guid || count != 1 || FindWeapon(player, id) is not { } material
                || material.LockOn != 0 || EquippedWeapon(player, material)
                || material.Skills.Any(s => s.SkillType == WeaponTable.SkillTypeRecast))
                return GrowthFailure(session, CmdBreak);
            bool same = (material.Detail, material.Particular, material.Level) == (target.Detail, target.Particular, target.Level);
            bool universal = material.Detail == 2 && material.Level == 1 && material.Particular == (template.Rarity > 3 ? 10000u : 10001u);
            if (!same && !universal) return GrowthFailure(session, CmdBreak);
            removed.Add(material);
        }

        var released = PartsToRelease(player, removed);
        if (!CommitGrowth(player, () =>
        {
            player.AddMoney(cost.CurrencyId, -cost.CurrencyCount);
            foreach (var item in removed) player.Items.Remove(item);
            foreach (var part in released) part.OwnGuid = 0;
            target.BreakLevel++;
            PromoteFirstFixedSkill(target, template.PassiveSkill1, (uint)(maxBreaks + 1));
        }))
            return GrowthFailure(session, CmdBreak, "保存失败，本次未消耗材料或晶币，请重试。");

        if (cost.CurrencyCount > 0) GameNotify.PushMoney(session, player, cost.CurrencyId);
        GameNotify.PushItemsRemoved(session, removed);
        GameNotify.PushItems(session, new[] { target }.Concat(released).ToArray());
        Ok(session, CmdBreak);
        return Task.CompletedTask;
    }

    private static void PromoteFirstFixedSkill(Item weapon, int fixedId, uint maxLevel)
    {
        if (fixedId <= 0) return;
        int index = weapon.Skills.FindIndex(skill =>
            skill.SkillType == WeaponTable.SkillTypePassive && skill.SkillId == (uint)fixedId);
        uint current = index < 0 ? 1u : Math.Max(1u, weapon.Skills[index].SkillLevel);
        if (current >= maxLevel) return;

        // Replace the list and the changed entry so a failed save can restore the exact old state.
        var skills = weapon.Skills.ToList();
        var upgraded = new ItemSkill { SkillType = WeaponTable.SkillTypePassive, SkillId = (uint)fixedId, SkillLevel = current + 1 };
        if (index >= 0)
            skills[index] = upgraded;
        else
        {
            int firstPassive = skills.FindIndex(skill => skill.SkillType == WeaponTable.SkillTypePassive);
            skills.Insert(firstPassive < 0 ? skills.Count : firstPassive, upgraded);
        }
        weapon.Skills = skills;
    }
    private Task DecomposeTransaction(ClientSession session,Player p,JsonObject? request)
    {
        if(request?["tbGuid"] is not JsonArray raw || raw.Count is <1 or >10000)return GrowthFailure(session,CmdDecompose);
        var seen=new HashSet<uint>();var removed=new List<Item>();var drops=new List<GdplN>();long gold=0;
        foreach(var node in raw)
        {
            if(!GrowthGuid(node,out uint id) || !seen.Add(id) || FindWeapon(p,id) is not {} item || item.LockOn!=0 || EquippedWeapon(p,item)
                || item.Skills.Any(s=>s.SkillType==4) || _weapons.Find(item.Detail,item.Particular,item.Level) is not {} row
                || !ValidGrowth(item,row))return GrowthFailure(session,CmdDecompose,"分解列表包含不可分解武器，本次没有分解任何武器。");
            long value=DecomposeGold((int)item.EnhanceLevel,row.Rarity);if(value<0)return GrowthFailure(session,CmdDecompose);
            gold+=value;if(gold>int.MaxValue)return GrowthFailure(session,CmdDecompose);
            drops.AddRange(_cards.DecomposeItems(row.Rarity,DecomposeParamGroup));removed.Add(item);
        }
        var returned=new List<int[]>();
        foreach(var drop in drops)
        {
            if(drop.Probability is <0 or >10000 || drop.N<=0)return GrowthFailure(session,CmdDecompose);
            if(drop.Probability>0 && _ctx.Rewards.Roll(drop.Probability))returned.Add(new[] {drop.G,drop.D,drop.P,drop.L,drop.N});
        }
        var awards=returned.Select(x=>x.ToArray()).ToList();if(gold>0)awards.Insert(0,new[] {15,1,1,1,(int)gold});
        var money=new Dictionary<int,long>();
        foreach(var a in awards)
        {
            var key=((uint)a[0],(uint)a[1],(uint)a[2],(uint)a[3]);
            if(_ctx.ItemTemplates.TryGetMoneyId(key.Item1,key.Item2,key.Item3,key.Item4,out int id))money[id]=money.GetValueOrDefault(id)+a[4];
            // Original weapon salvage returns only currency2/currency16. Reject an
            // unrecognized edited reward instead of silently losing an item on grant.
            else return GrowthFailure(session,CmdDecompose);
        }
        if(money.Any(kv=>p.GetMoney(kv.Key)<0 || p.GetMoney(kv.Key)+kv.Value>int.MaxValue))return GrowthFailure(session,CmdDecompose,"奖励数量已到上限，本次没有分解武器。");
        var released=PartsToRelease(p,removed);var granted=new RewardGrantResult();
        if(!CommitGrowth(p,()=>
        {
            foreach(var item in removed)p.Items.Remove(item);foreach(var part in released)part.OwnGuid=0;
            _ctx.Rewards.Grant(p,awards,RewardSource.Extra,granted);
            if(p.Money.Values.Any(v=>v<0))throw new OverflowException("Weapon decomposition money overflow");
        }))return GrowthFailure(session,CmdDecompose,"保存失败，本次没有分解武器，请重试。");
        GameNotify.PushItemsRemoved(session,removed);GameNotify.PushItems(session,released);GameNotify.PushRewards(session,p,granted);
        var tuples=new JsonArray();foreach(var a in returned)tuples.Add(new JsonArray(a[0],a[1],a[2],a[3],a[4]));
        Reply(session,CmdDecompose,new JsonArray((int)gold,tuples));return Task.CompletedTask;
    }
}
