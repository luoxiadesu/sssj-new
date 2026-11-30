using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

public sealed partial class WeaponFeature
{
    internal const string LocalCalibrationKey="weaponLocalCalibrationV1";
    internal const string LocalCalibrationPolicy="local-native-weapon-crit-pair-v1";
    internal const string LocalFightHash="a3163ba907e0232010ffc71eb2b24d86bf46bd66d7cf1117efaf63335c55e30d";
    internal static readonly int[] LocalCalibrationIds={40507,40510};
    internal Func<int,int>? LocalCalibrationDraw {get;set;}
    private bool _localCalibrationAvailable;
    private void InstallLocalCalibration(GameFeatureContext ctx,string directory)
    {
        string path=Path.Combine(directory,"FightSkill.txt");
        _localCalibrationAvailable=File.Exists(path) && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()==LocalFightHash;
        // The pin identifies the original sg2_random_wpskill_zmwl / jlcj passive records.
        // Their complete original MagicTb curves and native handlers are independently audited.
        ctx.OnPlayerLogin((session,player)=>
        {
            lock(player)
            {
                var versions=new JsonObject();var pending=new JsonObject();
                if(player.Extra.GetValueOrDefault(LocalCalibrationKey) is JsonObject root)
                    foreach(var row in root)
                        if(row.Value is JsonObject state && LocalInt(state["sequence"],out int seq) && seq>0
                            && state["stage"] is JsonValue stageValue && stageValue.TryGetValue<string>(out string? stage)
                            && stage is "pending" or "complete")
                        {versions[row.Key]=seq;pending[row.Key]=stage=="pending";}
                _ctx.LuaCalls.CallClientFunction(session,Function,new JsonObject {["nError"]=0,["nCmd"]=4,["syncOnly"]=true,
                    ["localCalibrationAvailable"]=_localCalibrationAvailable,["versions"]=versions,["pending"]=pending});
            }
        });
    }
    private static bool LocalInt(JsonNode? n,out int v){v=0;return n is JsonValue j && j.TryGetValue<int>(out v);}
    private static bool LocalCalibrationRequest(JsonObject? p)=>LocalInt(p?["nLocalCalibration"],out int value) && value==1;
    private static bool LocalState(Player p,uint guid,out JsonObject root,out JsonObject? state)
    {
        root=new();state=null;
        if(p.Extra.TryGetValue(LocalCalibrationKey,out var old))
        {if(old is not JsonObject o)return false;root=(JsonObject)o.DeepClone();}
        if(!root.TryGetPropertyValue(guid.ToString(),out var node))return true;
        if(node is not JsonObject entry || !LocalInt(entry["sequence"],out int seq) || seq<=0
            || entry["stage"] is not JsonValue s || !s.TryGetValue<string>(out string? stage) || stage is not ("pending" or "complete"))return false;
        state=entry;return true;
    }
    private static bool IsLocalPair(IEnumerable<ItemSkill> values)
    {
        var slots=values.ToArray();return slots.Length==2 && slots.Where((s,i)=>s.SkillId!=(uint)LocalCalibrationIds[i] || s.SkillLevel is <1 or >10).Any()==false;
    }
    private static List<ItemSkill>? LocalCurrent(Item item,WeaponCalibrationTable.Row row)
    {
        var slots=item.Skills.Where(s=>s.SkillType==2).ToArray();
        int prefix=Math.Max(1,row.Fixed.Count);
        bool fixedValid=row.Fixed.Count==0?slots.Length>0 && slots[0].SkillId==0 && slots[0].SkillLevel==0
            :slots.Take(row.Fixed.Count).Where((s,i)=>s.SkillId!=(uint)row.Fixed[i] || s.SkillLevel==0).Any()==false;
        if(slots.Length==prefix+2 && fixedValid && IsLocalPair(slots.Skip(prefix)))return item.Skills;
        // Preserve only recognizable legacy data; a new roll does not silently delete it.
        return WeaponCalibration.Baseline(item,row);
    }
    private Task LocalCalibrationReply(ClientSession session,Item target,JsonObject state,int cmd)
    {
        GameNotify.PushItem(session,target);
        _ctx.LuaCalls.CallClientFunction(session,Function,new JsonObject {["nError"]=0,["nCmd"]=cmd,["nGuid"]=target.Guid,
            ["nLocalCalibration"]=1,["nCandidateVersion"]=state["sequence"]!.DeepClone(),["localPending"]=state["stage"]!.GetValue<string>()=="pending"});
        return Task.CompletedTask;
    }
    private Task LocalCalibrationFailure(ClientSession session,int cmd,string reason)
    {
        _ctx.LuaCalls.CallClientFunction(session,Function,new JsonObject {["nError"]=1,["nCmd"]=cmd,["sError"]=reason});return Task.CompletedTask;
    }
    private Task LocalCalibration(ClientSession session,Player p,JsonObject request,bool choose)
    {
        int cmd=choose?CmdRecastChoose:CmdRecast;
        Task Bad(string why="校准未完成，请重新打开武器页；本次未消耗材料或晶币。")=>LocalCalibrationFailure(session,cmd,why);
        if(!_localCalibrationAvailable || !CalibrationGuid(request,out uint guid))return Bad();
        var targets=p.Items.Where(i=>i.Guid==guid).Take(2).ToArray();
        if(targets.Length!=1 || targets[0].Genre!=2 || targets[0].Count!=1)return Bad();
        var target=targets[0];var row=_calibration.Get(target);
        if(row is null || !LocalState(p,guid,out var root,out var old))return Bad();
        int sequence=old?["sequence"]!.GetValue<int>()??0;string stage=old?["stage"]!.GetValue<string>()??"complete";
        if(choose)
        {
            if(!LocalInt(request["nCandidateVersion"],out int version) || old is null || version!=sequence
                || !LocalInt(request["nSelect"],out int selection) || selection is not (1 or 2))return Bad();
            if(stage=="complete")
            {
                if(!LocalInt(old["selection"],out int previous) || previous!=selection)return Bad();
                return LocalCalibrationReply(session,target,old,cmd);
            }
            var current=LocalCurrent(target,row);var candidates=target.Skills.Where(s=>s.SkillType==4).ToArray();
            if(current is null || !IsLocalPair(candidates))return Bad();
            var next=current.Where(s=>s.SkillType!=4).ToList();
            if(selection==2)
            {
                var fixedSlots=next.Where(s=>s.SkillType==2).Take(row.Fixed.Count).ToArray();next.RemoveAll(s=>s.SkillType==2);next.AddRange(fixedSlots);
                // The original RefreshLevelInfo always overwrites level[0], even without a fixed skill.
                // Reserve an empty first slot on those templates so real random levels survive refresh.
                if(row.Fixed.Count==0)next.Add(new() {SkillType=2,SkillId=0,SkillLevel=0});
                next.AddRange(candidates.Select(s=>new ItemSkill {SkillType=2,SkillId=s.SkillId,SkillLevel=s.SkillLevel}));
            }
            old["stage"]="complete";old["selection"]=selection;
            using var mutation=new ActivityMutation(p);target.Skills=next;p.Extra[LocalCalibrationKey]=root;
            try{_ctx.Store.SaveRequired(p);mutation.Commit();}
            catch(Exception e){Log.Warn($"Local calibration choice rolled back: {e.Message}");return Bad();}
            return LocalCalibrationReply(session,target,old,cmd);
        }
        if(!LocalInt(request["nBaseVersion"],out int baseVersion) || baseVersion<0)return Bad();
        if(stage=="pending")
        {
            if(baseVersion<sequence-1 || baseVersion>sequence || LocalCurrent(target,row) is null || !IsLocalPair(target.Skills.Where(s=>s.SkillType==4)))return Bad();
            return LocalCalibrationReply(session,target,old!,cmd);
        }
        var baseline=LocalCurrent(target,row);
        if(baseVersion!=sequence || sequence==int.MaxValue || baseline is null || target.Skills.Any(s=>s.SkillType==4))return Bad();
        var stacks=p.Items.Where(i=>i.Genre==7 && i.Detail==8 && i.Particular==1 && i.Level==4 && i.Count>0 && i.LockOn==0 && i.OwnGuid==0).OrderBy(i=>i.Guid).ToArray();
        if(p.GetMoney(2)<WeaponCalibration.GoldCost || stacks.Sum(i=>(long)i.Count)<WeaponCalibration.MaterialCost
            || stacks.Any(i=>i.Guid==0 || p.Items.Count(x=>x.Guid==i.Guid)!=1))return Bad("校准材料或晶币不足，本次未消耗。");
        var skills=baseline.Where(s=>s.SkillType!=4).ToList();
        try
        {
            var seed=SHA256.HashData(Encoding.UTF8.GetBytes($"{LocalCalibrationPolicy}\n{p.Account.Length}:{p.Account}\n{guid}\n{sequence+1}\n{LocalFightHash}"));
            var random=new Random(BinaryPrimitives.ReadInt32LittleEndian(seed));
            foreach(int id in LocalCalibrationIds)
            {
                int roll=LocalCalibrationDraw is null?random.Next(10):LocalCalibrationDraw(10);
                if(roll is <0 or >=10)return Bad();skills.Add(new() {SkillType=4,SkillId=(uint)id,SkillLevel=(uint)(roll+1)});
            }
        }
        catch(Exception e){Log.Warn($"Local calibration draw left unchanged: {e.Message}");return Bad();}
        var entry=new JsonObject {["sequence"]=sequence+1,["stage"]="pending",["policy"]=LocalCalibrationPolicy};root[guid.ToString()]=entry;
        var changed=new List<Item>();var removed=new List<Item>();
        using(var mutation=new ActivityMutation(p))
        {
            int remaining=WeaponCalibration.MaterialCost;
            foreach(var item in stacks)
            {
                uint take=(uint)Math.Min((long)remaining,item.Count);if(take==0)break;item.Count-=take;remaining-=(int)take;
                if(item.Count==0){p.Items.Remove(item);removed.Add(item);}else changed.Add(item);
            }
            target.Skills=skills;p.SetMoney(2,p.GetMoney(2)-WeaponCalibration.GoldCost);p.Extra[LocalCalibrationKey]=root;
            try{_ctx.Store.SaveRequired(p);mutation.Commit();}
            catch(Exception e){Log.Warn($"Local calibration rolled back: {e.Message}");return Bad();}
        }
        GameNotify.PushMoney(session,p,2);GameNotify.PushItemsRemoved(session,removed);GameNotify.PushItems(session,changed);
        return LocalCalibrationReply(session,target,entry,cmd);
    }
}
