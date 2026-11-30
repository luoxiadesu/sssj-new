using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

public sealed partial class WeaponPartsRefitFeature
{
    internal const string RewriteKey = "weaponPartRewriteV1";
    internal const string RewritePolicy = "local-uniform-rewrite-special-v1";
    internal Func<int,int>? RewriteDraw { get; set; }
    private WeaponPartTable _parts = null!;
    private PartsRefitTable _refit = null!;
    private ItemBaseTable _items = null!;
    private void InstallRewrite(GameFeatureContext ctx)
    {
        string directory=Path.GetFullPath(ctx.Options.SettingDirectory);
        _parts=WeaponPartTable.Load(directory); _refit=PartsRefitTable.Load(directory); _items=ItemBaseTable.Load(directory);
        ctx.OnPlayerLogin(SyncRewriteVersions);
    }
    private void SyncRewriteVersions(ClientSession session,Player player)
    {
        lock(player)
        {
            var versions=new JsonObject();
            if(player.Extra.GetValueOrDefault(RewriteKey) is JsonObject root)
                foreach(var entry in root)
                    if(entry.Value is JsonObject o && Int(o["sequence"],out int sequence) && sequence>0)
                        versions[entry.Key]=sequence;
            _ctx.LuaCalls.CallClient(session,CmdOverwrite,new JsonObject {["syncOnly"]=true,["versions"]=versions});
        }
    }
    private static bool Int(JsonNode? node,out int value) {value=0;return node is JsonValue v && v.TryGetValue<int>(out value);}
    private static bool GuidValue(JsonNode? node,out uint value) {value=0;return node is JsonValue v && v.TryGetValue<uint>(out value) && value>0;}
    private static bool Bool(JsonNode? node,out bool value)
    {
        value=false;if(node is not JsonValue v)return false;
        if(v.TryGetValue<bool>(out value))return true;
        if(v.TryGetValue<int>(out int n) && n is 0 or 1){value=n==1;return true;}return false;
    }
    private static Item? Instance(Player p,uint guid,uint genre)
    {
        var matches=p.Items.Where(i=>i.Guid==guid).Take(2).ToArray();
        return matches.Length==1 && matches[0].Genre==genre && matches[0].Count==1?matches[0]:null;
    }
    private static bool State(Player p,uint guid,out JsonObject root,out JsonObject? entry)
    {
        root=new();entry=null;
        if(p.Extra.TryGetValue(RewriteKey,out var node))
        {if(node is not JsonObject o)return false;root=(JsonObject)o.DeepClone();}
        if(!root.TryGetPropertyValue(guid.ToString(),out var record))return true;
        if(record is not JsonObject r || !Int(r["sequence"],out int seq) || seq<=0
            || r["stage"] is not JsonValue s || !s.TryGetValue<string>(out string? stage)
            || stage is not ("special" or "attributes" or "normal" or "complete"))return false;
        entry=r;return true;
    }
    private static bool Current(WeaponPartData data,WeaponPartTable.Row row) => data.Original.Count is >=1 and <=2
        && data.Attributes.Where((a,i)=>a.AType!=row.Attributes[i].Type || a.AValue<row.Attributes[i].Minimum || a.AValue>row.Attributes[i].Maximum).Any()==false;
    private static bool NoCandidates(WeaponPartData d)=>d.Pending.Count==0 && d.PendingSpecial==0
        && d.PendingAttributes.All(a=>a.AType==0 && a.AValue==0);
    private static bool Candidate(WeaponPartData d,WeaponPartTable.Row row)=>d.Pending.Count==0
        && d.PendingAttributes.Where((a,i)=>a.AType!=row.Attributes[i].Type || a.AValue<row.Attributes[i].Minimum || a.AValue>row.Attributes[i].Maximum).Any()==false;
    private Task Failure(ClientSession s,int cmd,JsonNode? param,string reason="invalid_request")
    {
        var reply=param is JsonObject o?(JsonObject)o.DeepClone():new JsonObject();
        reply["nError"]=1;reply["nReason"]=reason;
        if(cmd==CmdOverwrite){reply["hasSp"]=false;reply["id"]=0;}
        _ctx.LuaCalls.CallClient(s,cmd,reply);return Task.CompletedTask;
    }
    private Task RewriteReply(ClientSession s,Item target,JsonObject entry,bool overwrite,bool choice=false,int type=3)
    {
        GameNotify.PushItem(s,target);
        var reply=new JsonObject {["nCandidateVersion"]=entry["sequence"]!.DeepClone()};
        if(overwrite)
        {reply["partGuid"]=target.Guid;reply["nType"]=4;reply["hasSp"]=entry["stage"]!.GetValue<string>()=="special";reply["id"]=0;}
        else {reply["guid"]=target.Guid;reply["bNew"]=choice;reply["nType"]=type;}
        _ctx.LuaCalls.CallClient(s,overwrite?CmdOverwrite:CmdSave,reply);return Task.CompletedTask;
    }
    private Task OnRewrite(ClientSession session,int cmd,JsonNode? parameter)
    {
        if(session.Tag is not Player p)return Task.CompletedTask;
        lock(p)
        {
            if(parameter is JsonObject request && Int(request["nType"],out int operation) && operation is >=1 and <=3)
                return OnAffixOperation(session,cmd,request,p,operation);
            if(parameter is not JsonObject o || !Int(o["nType"],out int op) || op!=4)
                return OnUnavailable(session,cmd,parameter);
            if(!GuidValue(o["partGuid"],out uint guid) || !Int(o["nBaseVersion"],out int version) || version<0
                || Instance(p,guid,4) is not {} target || _parts.Get(target) is not {} rule
                || !WeaponPartData.TryDecode(target,rule,out var decoded) || !Current(decoded!,rule)
                || WeaponPartInitialization.LegacyPending(p,guid) || !State(p,guid,out var root,out var old))return Failure(session,cmd,o);
            var data=decoded!;int sequence=old?["sequence"]!.GetValue<int>()??0;
            string stage=old?["stage"]!.GetValue<string>()??"complete";
            if(stage!="complete")
            {
                if(!Candidate(data,rule) || (stage=="special")!=(data.PendingSpecial>0) || version<sequence-1 || version>sequence)
                    return Failure(session,cmd,o);
                return RewriteReply(session,target,old!,true);
            }
            if(version!=sequence || !NoCandidates(data) || sequence==int.MaxValue
                || !Bool(o["remainOrgPlus"],out bool retain) || !Int(o["srCoinNum"],out int sr) || sr<0 || sr>100000
                || !Int(o["ssrCoinNum"],out int ssr) || ssr<0 || ssr>100000
                || o["ItemGuids"] is not JsonArray ids || ids.Count>10000)return Failure(session,cmd,o,"stale_or_invalid_request");
            var cost=_refit.Overwrite((int)target.Detail,(int)target.Level);
            if(cost is null || cost.CurrencyId<=0 || cost.RewriteCost<=0 || cost.RewriteItem.Count!=3
                || cost.RewriteItem.Any(v=>v<=0) || p.GetMoney(cost.CurrencyId)<cost.RewriteCost)return Failure(session,cmd,o,"insufficient_resources");
            var removals=new List<Item>();var seen=new HashSet<uint>();long points=0,progress=0;
            foreach(var id in ids)
            {
                if(!GuidValue(id,out uint g) || g==guid || !seen.Add(g) || Instance(p,g,4) is not {} material
                    || material.LockOn!=0 || material.Level is not (3 or 4) || _parts.Get(material) is not {} mr
                    || !WeaponPartData.TryDecode(material,mr,out var md) || !NoCandidates(md!)
                    || WeaponPartInitialization.LegacyPending(p,g) || !State(p,g,out _,out var pending)
                    || pending is not null && pending["stage"]!.GetValue<string>()!="complete")return Failure(session,cmd,o);
                removals.Add(material);points+=cost.RewriteItem[(int)material.Level-2];progress+=rule.SpecialProgressIncrements[(int)material.Level-3];
            }
            var deductions=new Dictionary<Item,uint>();
            bool Coins(int rarity,int count)
            {
                if(count==0)return true;
                var template=_items.Get(9,22,1,(uint)rarity);
                if(template is null || !int.TryParse(template.ExtParam1,out int value) || value<=0
                    || !int.TryParse(template.ExtParam2,out int gain) || gain<0)return false;
                var stacks=p.Items.Where(i=>i.Genre==9 && i.Detail==22 && i.Particular==1 && i.Level==rarity && i.Count>0 && i.LockOn==0 && i.OwnGuid==0).OrderBy(i=>i.Guid).ToArray();
                if(stacks.Any(i=>i.Guid==0 || p.Items.Count(x=>x.Guid==i.Guid)!=1) || stacks.Sum(i=>(long)i.Count)<count)return false;
                int remaining=count;
                foreach(var item in stacks){uint take=(uint)Math.Min((long)remaining,item.Count);if(take>0)deductions[item]=take;remaining-=(int)take;if(remaining==0)break;}
                points+=(long)value*count;progress+=(long)gain*count;return true;
            }
            if(!Coins(3,sr) || !Coins(4,ssr) || points<cost.RewriteItem[0])return Failure(session,cmd,o,"insufficient_resources");
            WeaponPartData next;
            try
            {
                string seed=$"{RewritePolicy}\n{p.Account.Length}:{p.Account}\n{guid}\n{sequence+1}\n{_parts.SourceHash}";
                var random=new Random(BinaryPrimitives.ReadInt32LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(seed))));
                int Draw(int maximum){int n=RewriteDraw is null?random.Next(maximum):RewriteDraw(maximum);if(n<0 || n>=maximum)throw new InvalidDataException("Rewrite random draw out of bounds");return n;}
                var attributes=rule.Attributes.Select((a,i)=>new ItemAttr {AType=a.Type,
                    AValue=retain && data.Attributes[i].AValue>0?data.Attributes[i].AValue:checked(a.Minimum+Draw(checked(a.Maximum-a.Minimum+1)))}).ToArray();
                long total=data.SpecialProgress+progress;int special=total>=rule.SpecialProgressCap?rule.SpecialPool[Draw(rule.SpecialPool.Count)]:0;
                // Explicit local policy: one uniform special candidate at the cap; reset meter and discard overflow.
                next=data with {PendingAttributes=attributes,PendingSpecial=special,SpecialProgress=special>0?0:(int)total};
                next.Encode();
            }
            catch(Exception e){Log.Warn($"Part rewrite generation left unchanged: {e.Message}");return Failure(session,cmd,o);}
            var entry=new JsonObject {["sequence"]=sequence+1,["stage"]=next.PendingSpecial>0?"special":"attributes",["policy"]=RewritePolicy,["sourceHash"]=_parts.SourceHash};
            root[guid.ToString()]=entry;
            if(!CommitRewrite(p,target,next,root,cost.CurrencyId,cost.RewriteCost,removals,deductions,out var changed,out var removed))return Failure(session,cmd,o,"save_failed");
            GameNotify.PushMoney(session,p,cost.CurrencyId);GameNotify.PushItemsRemoved(session,removed);GameNotify.PushItems(session,changed);
            return RewriteReply(session,target,entry,true);
        }
    }
    private bool CommitRewrite(Player p,Item target,WeaponPartData data,JsonObject root,int currency,int price,
        IReadOnlyList<Item> materials,Dictionary<Item,uint> deductions,out Item[] changed,out Item[] removed)
    {
        var oldItems=p.Items.ToArray();var oldCounts=deductions.Keys.ToDictionary(i=>i,i=>i.Count);
        var oldAttrs=target.Attrs;var oldSkills=target.Skills;bool existed=p.Extra.TryGetValue(RewriteKey,out var oldNode);
        bool hadMoney=p.Money.ContainsKey(currency);int money=p.GetMoney(currency);
        var weaponLinks=p.Items.Where(i=>i.Genre==2 && i.Inlay is not null && materials.Any(m=>
            i.Inlay.Barrel==m.Guid || i.Inlay.Ammo==m.Guid || i.Inlay.Sight==m.Guid || i.Inlay.Grip==m.Guid))
            .Select(i=>(Item:i,Link:i.Inlay!,i.Inlay!.Barrel,i.Inlay.Ammo,i.Inlay.Sight,i.Inlay.Grip)).ToArray();
        var fields=data.Encode();target.Attrs=fields.Attributes;target.Skills=fields.Skills;p.Extra[RewriteKey]=root;
        foreach(var m in materials)p.Items.Remove(m);
        foreach(var pair in deductions){pair.Key.Count-=pair.Value;if(pair.Key.Count==0)p.Items.Remove(pair.Key);}
        var ids=materials.Select(i=>i.Guid).ToHashSet();
        foreach(var w in weaponLinks)
        {if(ids.Contains(w.Link.Barrel))w.Link.Barrel=0;if(ids.Contains(w.Link.Ammo))w.Link.Ammo=0;if(ids.Contains(w.Link.Sight))w.Link.Sight=0;if(ids.Contains(w.Link.Grip))w.Link.Grip=0;}
        if(price>0)p.SetMoney(currency,money-price);
        try{_ctx.Store.SaveRequired(p);}
        catch(Exception e)
        {
            target.Attrs=oldAttrs;target.Skills=oldSkills;p.Items.Clear();p.Items.AddRange(oldItems);
            foreach(var pair in oldCounts)pair.Key.Count=pair.Value;
            foreach(var w in weaponLinks){w.Link.Barrel=w.Barrel;w.Link.Ammo=w.Ammo;w.Link.Sight=w.Sight;w.Link.Grip=w.Grip;}
            if(existed)p.Extra[RewriteKey]=oldNode;else p.Extra.Remove(RewriteKey);
            if(hadMoney)p.SetMoney(currency,money);else p.Money.Remove(currency);
            Log.Warn($"Part rewrite transaction rolled back: {e.Message}");changed=removed=Array.Empty<Item>();return false;
        }
        removed=materials.Concat(deductions.Keys.Where(i=>i.Count==0)).ToArray();
        changed=weaponLinks.Select(w=>w.Item).Concat(deductions.Keys.Where(i=>i.Count>0)).ToArray();return true;
    }
    private Task OnRewriteSave(ClientSession session,int cmd,JsonNode? parameter)
    {
        if(session.Tag is not Player p)return Task.CompletedTask;
        lock(p)
        {
            if(parameter is JsonObject request && GuidValue(request["guid"],out uint affixGuid)
                && State(p,affixGuid,out _,out var affixEntry) && affixEntry is not null
                && Int(affixEntry["operation"],out int operation) && operation is >=1 and <=3)
                return OnAffixSave(session,cmd,request,p);
            if(parameter is not JsonObject o || !Int(o["nType"],out int type) || type is not (2 or 3))return OnUnavailable(session,cmd,parameter);
            if(!GuidValue(o["guid"],out uint guid) || !Int(o["nCandidateVersion"],out int version) || !Bool(o["bNew"],out bool choice)
                || Instance(p,guid,4) is not {} target || _parts.Get(target) is not {} row || !WeaponPartData.TryDecode(target,row,out var decoded)
                || !Current(decoded!,row) || WeaponPartInitialization.LegacyPending(p,guid) || !State(p,guid,out var root,out var entry)
                || entry is null || entry["sequence"]!.GetValue<int>()!=version)return Failure(session,cmd,o,"stale_or_invalid_request");
            var data=decoded!;string stage=entry["stage"]!.GetValue<string>();string key=type==2?"specialChoice":"attributeChoice";
            if(entry.TryGetPropertyValue(key,out var previous))
            {
                if(!Bool(previous,out bool old) || old!=choice)return Failure(session,cmd,o,"conflicting_choice");
                return RewriteReply(session,target,entry,false,choice,type);
            }
            if(!Candidate(data,row) || type==2 && (stage!="special" || data.PendingSpecial==0)
                || type==3 && (stage!="attributes" || data.PendingSpecial!=0))return Failure(session,cmd,o);
            WeaponPartData next;
            if(type==2)
            {next=data with {Special=choice?data.PendingSpecial:data.Special,PendingSpecial=0};entry["stage"]="attributes";}
            else
            {next=data with {Attributes=choice?data.PendingAttributes:data.Attributes,PendingAttributes=Enumerable.Range(0,3).Select(_=>new ItemAttr()).ToArray()};entry["stage"]="complete";}
            entry[key]=choice;
            if(!CommitRewrite(p,target,next,root,0,0,Array.Empty<Item>(),new(),out _,out _))return Failure(session,cmd,o,"save_failed");
            return RewriteReply(session,target,entry,false,choice,type);
        }
    }
}
