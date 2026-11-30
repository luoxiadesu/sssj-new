using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

public sealed partial class WeaponPartsRefitFeature
{
    internal const string AffixPolicy = "local-uniform-affix-activation-charge-v1";
    internal const string ForceDualKey = "phoneGmForceDualPartAffixes";
    internal static string GmSetForceDual(Player player, int value)
    {
        if (value is not (0 or 1)) throw new ArgumentException("请输入 1 开启或 0 恢复原覆写规则。");
        if (value == 1) player.Extra[ForceDualKey] = JsonValue.Create(true);
        else player.Extra.Remove(ForceDualKey);
        return value == 1 ? "新生成的零件覆写结果将有两条普通词条。原消耗和确认流程保留。"
            : "已恢复原零件覆写规则，已有候选仍可确认。";
    }
    private static bool ForceDual(JsonNode? value) => value is JsonValue flag && flag.TryGetValue<bool>(out var active) && active;
    // These random choices are local policy. Costs, fields and +1 charge display come from the client/config.
    private static bool ValidAffixes(WeaponPartData data, Item target)
    {
        int cap=target.Level==4?PartsRefitTable.MaxAffixPointSsr:PartsRefitTable.MaxAffixPointSr;
        return data.Original.All(a=>a.OriginalPoint>0 && (long)a.OriginalPoint+a.ChargePoint<=cap);
    }
    private static int Operation(JsonObject entry)=>Int(entry["operation"],out int value)?value:4;
    private static string NextAffixStage(int operation)=>operation==3?"complete":"normal";
    private static bool AffixCandidate(WeaponPartData data,JsonObject entry,WeaponPartTable.Row row)
    {
        int op=Operation(entry);
        if(op is <1 or >3 || data.PendingAttributes.Any(a=>a.AType!=0 || a.AValue!=0))return false;
        int expected=op==1?(ForceDual(entry["forceDual"])?2:data.Original.Count):op==2?data.Original.Count+1:0;
        if(data.Pending.Count!=expected || data.Pending.Where((a,i)=>op!=2 || i!=0).Any(a=>a.OriginalPoint<row.MinimumPoint
            || a.OriginalPoint>row.MaximumPoint || a.ChargePoint!=0))return false;
        // Activation keeps the existing affix, including charge, as the first slot.
        if(op==2 && (data.Original.Count!=1 || data.Pending[0]!=data.Original[0]))return false;
        return true;
    }
    private Task AffixReply(ClientSession session,Item target,JsonObject entry,bool overwrite,bool choice=false,int type=1)
    {
        GameNotify.PushItem(session,target);
        var reply=new JsonObject {["nCandidateVersion"]=entry["sequence"]!.DeepClone()};
        if(overwrite)
        {
            reply["partGuid"]=target.Guid;reply["nType"]=Operation(entry);
            reply["hasSp"]=entry["stage"]!.GetValue<string>()=="special";
            reply["id"]=Int(entry["chargeId"],out int id)?id:0;
        }
        else {reply["guid"]=target.Guid;reply["bNew"]=choice;reply["nType"]=type;}
        _ctx.LuaCalls.CallClient(session,overwrite?CmdOverwrite:CmdSave,reply);return Task.CompletedTask;
    }
    private Task OnAffixOperation(ClientSession session,int cmd,JsonObject o,Player p,int op)
    {
        if(!GuidValue(o["partGuid"],out uint guid) || !Int(o["nBaseVersion"],out int version) || version<0
            || Instance(p,guid,4) is not {} target || _parts.Get(target) is not {} rule
            || !WeaponPartData.TryDecode(target,rule,out var decoded) || !Current(decoded!,rule) || !ValidAffixes(decoded!,target)
            || WeaponPartInitialization.LegacyPending(p,guid) || !State(p,guid,out var root,out var old))return Failure(session,cmd,o);
        var data=decoded!;int sequence=old?["sequence"]!.GetValue<int>()??0;
        string stage=old?["stage"]!.GetValue<string>()??"complete";
        if(stage!="complete")
        {
            if(Operation(old!)!=op || !AffixCandidate(data,old!,rule) || (stage=="special")!=(data.PendingSpecial>0)
                || stage is not ("special" or "normal") || version<sequence-1 || version>sequence)return Failure(session,cmd,o);
            return AffixReply(session,target,old!,true);
        }
        // Charge commits immediately. A retransmitted generation packet replays the result without another +1 or cost.
        if(old is not null && Operation(old)==3 && op==3 && version==sequence-1 && NoCandidates(data))
            return AffixReply(session,target,old,true);
        if(version!=sequence || !NoCandidates(data) || sequence==int.MaxValue
            || !Int(o["srCoinNum"],out int sr) || sr<0 || sr>100000
            || !Int(o["ssrCoinNum"],out int ssr) || ssr<0 || ssr>100000
            || o["ItemGuids"] is not JsonArray ids || ids.Count>10000)return Failure(session,cmd,o,"stale_or_invalid_request");
        var cost=_refit.Overwrite((int)target.Detail,(int)target.Level);int price=cost?.CostOf(op)??0;
        if(cost is null || cost.CurrencyId<=0 || price<=0 || p.GetMoney(cost.CurrencyId)<price)return Failure(session,cmd,o,"insufficient_resources");
        var materials=new List<Item>();var deductions=new Dictionary<Item,uint>();long progress=0;
        bool TakeStacks(uint genre,uint detail,uint particular,uint level,int count)
        {
            var stacks=p.Items.Where(i=>i.Genre==genre && i.Detail==detail && i.Particular==particular && i.Level==level
                && i.Count>0 && i.LockOn==0 && i.OwnGuid==0).OrderBy(i=>i.Guid).ToArray();
            if(stacks.Any(i=>i.Guid==0 || p.Items.Count(x=>x.Guid==i.Guid)!=1) || stacks.Sum(i=>(long)i.Count)<count)return false;
            int remaining=count;
            foreach(var item in stacks)
            {uint take=(uint)Math.Min((long)remaining,item.Count);if(take>0)deductions[item]=take;remaining-=(int)take;if(remaining==0)break;}
            return true;
        }
        if(op==1)
        {
            if(cost.ItemNum.Count!=3 || cost.ItemNum.Any(v=>v<=0))return Failure(session,cmd,o);
            long points=0;var seen=new HashSet<uint>();
            foreach(var id in ids)
            {
                if(!GuidValue(id,out uint g) || g==guid || !seen.Add(g) || Instance(p,g,4) is not {} material
                    || material.LockOn!=0 || material.Level is not (3 or 4) || _parts.Get(material) is not {} mr
                    || !WeaponPartData.TryDecode(material,mr,out var md) || !NoCandidates(md!)
                    || WeaponPartInitialization.LegacyPending(p,g) || !State(p,g,out _,out var pending)
                    || pending is not null && pending["stage"]!.GetValue<string>()!="complete")return Failure(session,cmd,o);
                materials.Add(material);points+=cost.ItemNum[(int)material.Level-2];progress+=rule.SpecialProgressIncrements[(int)material.Level-3];
            }
            bool Coins(int rarity,int count)
            {
                if(count==0)return true;var template=_items.Get(9,22,1,(uint)rarity);
                if(template is null || !int.TryParse(template.ExtParam1,out int value) || value<=0
                    || !int.TryParse(template.ExtParam2,out int gain) || gain<0 || !TakeStacks(9,22,1,(uint)rarity,count))return false;
                points+=(long)value*count;progress+=(long)gain*count;return true;
            }
            if(!Coins(3,sr) || !Coins(4,ssr) || points<cost.ItemNum[0])return Failure(session,cmd,o,"insufficient_resources");
        }
        else
        {
            int cap=target.Level==4?PartsRefitTable.MaxAffixPointSsr:PartsRefitTable.MaxAffixPointSr;
            if(ids.Count!=0 || sr!=0 || ssr!=0 || op==2 && data.Original.Count!=1
                || op==3 && data.Original.All(a=>a.OriginalPoint+a.ChargePoint>=cap))return Failure(session,cmd,o,"no_available_affix");
            var tuple=op==2?cost.ActiveItem:cost.ChargeItem;
            if(tuple.Count!=5 || tuple.Any(n=>n<=0) || _items.Get((uint)tuple[0],(uint)tuple[1],(uint)tuple[2],(uint)tuple[3]) is null
                || !TakeStacks((uint)tuple[0],(uint)tuple[1],(uint)tuple[2],(uint)tuple[3],tuple[4]))return Failure(session,cmd,o,"insufficient_resources");
            progress=(long)rule.SpecialProgressIncrements[op==2?3:2]*tuple[4];
        }
        bool forceDual=op==1 && _ctx.Options.ServerName=="手机单机" && ForceDual(p.Extra.GetValueOrDefault(ForceDualKey));
        WeaponPartData next;int chargeId=0;
        try
        {
            string seed=$"{AffixPolicy}\n{p.Account.Length}:{p.Account}\n{guid}\n{sequence+1}\n{op}\n{_parts.SourceHash}";
            var random=new Random(BinaryPrimitives.ReadInt32LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(seed))));
            int Draw(int maximum){int value=RewriteDraw is null?random.Next(maximum):RewriteDraw(maximum);if(value<0 || value>=maximum)throw new InvalidDataException("Affix draw out of bounds");return value;}
            WeaponPartAffix Roll(List<int> pool)
            {int index=Draw(pool.Count),id=pool[index];pool.RemoveAt(index);return new(id,checked(rule.MinimumPoint+Draw(rule.MaximumPoint-rule.MinimumPoint+1)),0);}
            if(op==1)
            {
                var pool=rule.NormalPool.ToList();var pending=Enumerable.Range(0,forceDual?2:data.Original.Count).Select(_=>Roll(pool)).ToArray();
                next=data with {Pending=pending};
            }
            else if(op==2)
            {
                var pool=rule.NormalPool.Except(data.Original.Select(a=>a.Id)).ToList();
                next=data with {Pending=data.Original.Concat(new[] {Roll(pool)}).ToArray()};
            }
            else
            {
                int cap=target.Level==4?PartsRefitTable.MaxAffixPointSsr:PartsRefitTable.MaxAffixPointSr;
                var eligible=data.Original.Select((a,i)=>(Affix:a,Index:i)).Where(x=>x.Affix.OriginalPoint+x.Affix.ChargePoint<cap).ToArray();
                var selected=eligible[Draw(eligible.Length)];var current=data.Original.ToArray();chargeId=selected.Affix.Id;
                current[selected.Index]=selected.Affix with {ChargePoint=selected.Affix.ChargePoint+1};next=data with {Original=current};
            }
            long total=data.SpecialProgress+progress;int special=total>=rule.SpecialProgressCap?rule.SpecialPool[Draw(rule.SpecialPool.Count)]:0;
            next=next with {PendingSpecial=special,SpecialProgress=special>0?0:checked((int)total)};next.Encode();
        }
        catch(Exception e){Log.Warn($"Affix generation left unchanged: {e.Message}");return Failure(session,cmd,o);}
        var entry=new JsonObject {["sequence"]=sequence+1,["stage"]=next.PendingSpecial>0?"special":NextAffixStage(op),
            ["operation"]=op,["chargeId"]=chargeId,["policy"]=AffixPolicy,["sourceHash"]=_parts.SourceHash};root[guid.ToString()]=entry;
        if(forceDual)entry["forceDual"]=true;
        if(!CommitRewrite(p,target,next,root,cost.CurrencyId,price,materials,deductions,out var changed,out var removed))return Failure(session,cmd,o,"save_failed");
        GameNotify.PushMoney(session,p,cost.CurrencyId);GameNotify.PushItemsRemoved(session,removed);GameNotify.PushItems(session,changed);
        return AffixReply(session,target,entry,true);
    }
    private Task OnAffixSave(ClientSession session,int cmd,JsonObject o,Player p)
    {
        if(!GuidValue(o["guid"],out uint guid) || !Int(o["nCandidateVersion"],out int version) || !Bool(o["bNew"],out bool choice)
            || !Int(o["nType"],out int type) || type is not (1 or 2) || Instance(p,guid,4) is not {} target
            || _parts.Get(target) is not {} row || !WeaponPartData.TryDecode(target,row,out var decoded) || !Current(decoded!,row)
            || !ValidAffixes(decoded!,target) || WeaponPartInitialization.LegacyPending(p,guid)
            || !State(p,guid,out var root,out var entry) || entry is null || entry["sequence"]!.GetValue<int>()!=version)return Failure(session,cmd,o);
        int op=Operation(entry);var data=decoded!;string stage=entry["stage"]!.GetValue<string>();string key=type==2?"specialChoice":"normalChoice";
        if(entry.TryGetPropertyValue(key,out var previous))
        {
            if(!Bool(previous,out bool old) || old!=choice)return Failure(session,cmd,o,"conflicting_choice");
            return AffixReply(session,target,entry,false,choice,type);
        }
        if(!AffixCandidate(data,entry,row) || type==2 && (stage!="special" || data.PendingSpecial==0)
            || type==1 && (stage!="normal" || data.PendingSpecial!=0 || op==3))return Failure(session,cmd,o);
        WeaponPartData next;
        if(type==2)
        {next=data with {Special=choice?data.PendingSpecial:data.Special,PendingSpecial=0};entry["stage"]=NextAffixStage(op);}
        else
        {next=data with {Original=choice?data.Pending:data.Original,Pending=Array.Empty<WeaponPartAffix>()};entry["stage"]="complete";}
        entry[key]=choice;
        if(!CommitRewrite(p,target,next,root,0,0,Array.Empty<Item>(),new(),out _,out _))return Failure(session,cmd,o,"save_failed");
        return AffixReply(session,target,entry,false,choice,type);
    }
}
