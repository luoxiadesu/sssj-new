using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SssjServer.Core;
using SssjServer.Game.Config;
namespace SssjServer.Game.Handlers;

public sealed partial class CafePetFeature
{
    internal Func<long> Clock = () => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private readonly HashSet<int> _weeklyPetMissions = new();
    private readonly Dictionary<int,MissionEntry> _petMissions = new();
    private readonly Dictionary<int,(int[][] Conditions,int Buff,int Language,List<int[]> Items)> _pawAwards = new();
    internal const string ProgressKey = "cafePetProgressV1";
    private const string BonusPawsKey = "gmBonusPaws";
    private void InstallPetExtensions(GameFeatureContext ctx)
    {
        string settings=Path.GetFullPath(ctx.Options.SettingDirectory);
        var missions=SettingTable.Load(Path.Combine(settings,"Mission.txt"));
        if(missions is not null)foreach(var row in missions.Rows)
        {
            int weekly=missions.Int(row,"Mission");if(weekly>0)_weeklyPetMissions.Add(weekly);
            foreach(int root in new[]{weekly,missions.Int(row,"Achievement")})
            {
                int id=root;var seen=new HashSet<int>();
                while(id>0&&seen.Add(id)&&ctx.Missions.GetAchieveOther(id) is MissionEntry entry)
                {_petMissions[id]=entry;id=entry.PreId;}
            }
        }
        var awards=SettingTable.Load(Path.Combine(settings,"PetRikiAward.txt"));
        if(awards is not null)foreach(var row in awards.Rows)
        {
            int id=awards.Int(row,"Id");if(id<=0)continue;
            var conditions=Regex.Matches(awards.Str(row,"Condition"),@"\{\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*\}")
                .Select(m=>new[]{int.Parse(m.Groups[1].Value),int.Parse(m.Groups[2].Value),int.Parse(m.Groups[3].Value)}).ToArray();
            _pawAwards[id]=(conditions,awards.Int(row,"BuffAward"),awards.Int(row,"TransAward"),CardTable.ParseGdplList(awards.Str(row,"ItemAward")).Select(g=>new[]{g.G,g.D,g.P,g.L,g.N}).ToList());
        }
        ctx.OnPlayerPrepare((session,p)=>TryPetChange(session,p,CafePetState.Read(p),()=>{}));
    }
    private void PetError(ClientSession session)=>Reply(session,"PetOperationError",new JsonObject{["nError"]=1});
    internal static long PetWeek(long now)=>(long)Math.Floor(((now+4*3600L)/86400.0+3)/7);
    private JsonObject RefreshPetWeek(Player p,long now)
    {
        var meta=p.Extra.GetValueOrDefault(ProgressKey) as JsonObject??new JsonObject();p.Extra[ProgressKey]=meta;
        long week=PetWeek(now);bool known=long.TryParse(meta["week"]?.ToString(),out long old);
        if(!known||week>old)
        {
            if(known)foreach(int id in _weeklyPetMissions)p.SetTask(18,id,0);
            meta["week"]=week;meta["weekFoodRemainder"]=0;
        }
        return meta;
    }
    private void SetPetProgress(Player p,MissionEntry e,long amount,bool increment=false)
    {
        int current=p.GetTask(18,e.Id);long previous=MissionFeature.ProgressOf(current);
        int progress=(int)Math.Clamp(increment?previous+amount:Math.Max(previous,amount),0,0x3fffffff);
        p.SetTask(18,e.Id,MissionFeature.ComposeTaskValue(progress,MissionFeature.ClaimedOf(current)));
    }
    private void AdvancePetEvent(Player p,int type,int amount,int parameter,long now,bool skipWeekly=false)
    {
        RefreshPetWeek(p,now);
        foreach(var e in _petMissions.Values)
            if(e.AchieveType==type&&(!skipWeekly||!_weeklyPetMissions.Contains(e.Id))
                &&(type is not (242 or 243 or 252)||e.Counts.ElementAtOrDefault(1)==parameter))SetPetProgress(p,e,amount,true);
    }
    private void RecordPetFood(Player p,int seconds,long last,long now)
    {
        if(seconds<=0||_petMissions.Count==0)return;
        var meta=RefreshPetWeek(p,now);long total=seconds+ReadInt(meta["foodRemainder"],0);
        meta["foodRemainder"]=total%SecondsPerFoodPoint;
        AdvancePetEvent(p,247,(int)(total/SecondsPerFoodPoint),0,now,skipWeekly:true);
        // Only consumption occurring after this week's boundary contributes to its tasks.
        long day=(long)Math.Floor((now+4*3600L)/86400.0),weekStart=(day-(day+3)%7)*86400-4*3600;
        long recent=Math.Max(0,Math.Min(now,last+seconds)-Math.Max(last,weekStart));
        long weekly=recent+ReadInt(meta["weekFoodRemainder"],0);meta["weekFoodRemainder"]=weekly%SecondsPerFoodPoint;
        foreach(int id in _weeklyPetMissions)if(_petMissions[id].AchieveType==247)SetPetProgress(p,_petMissions[id],weekly/SecondsPerFoodPoint,true);
    }
    private void RefreshPetDerived(Player p,CafePetState state,long now)
    {
        var meta = RefreshPetWeek(p, now);
        long paws = Math.Max(0, ReadInt(meta[BonusPawsKey], 0));
        foreach(var tpl in _table.PetTemplates.Values)
        {
            int id=RikiTaskId(tpl.Id),old=p.GetTask(TaskGroup,id);
            var owned=state.Pets.Where(pet=>pet.TemplateId==tpl.Id).ToArray();
            int count=Math.Max(old&0x7fff,owned.Length),max=Math.Max((old>>15)&0x7fff,(int)owned.Select(pet=>pet.Lv).DefaultIfEmpty().Max());
            p.SetTask(TaskGroup,id,Math.Min(0x7fff,count)|(Math.Min(0x7fff,max)<<15));
            if(count>0)paws+=tpl.Paw;
        }
        p.SetTask(TaskGroup, 1405, (int)Math.Min(int.MaxValue, paws));
        foreach(var e in _petMissions.Values.Where(e=>!_weeklyPetMissions.Contains(e.Id)))
        {
            long count=e.AchieveType switch
            {
                241=>_table.PetTemplates.Values.Sum(t=>(long)(p.GetTask(TaskGroup,RikiTaskId(t.Id))&0x7fff)),
                242=>_table.PetTemplates.Values.Where(t=>t.Type==e.Counts.ElementAtOrDefault(1)).Sum(t=>(long)(p.GetTask(TaskGroup,RikiTaskId(t.Id))&0x7fff)),
                243=>_table.PetTemplates.Values.Where(t=>t.Rare==e.Counts.ElementAtOrDefault(1)).Sum(t=>(long)(p.GetTask(TaskGroup,RikiTaskId(t.Id))&0x7fff)),
                245=>state.Pets.Sum(pet=>(long)pet.Lv),
                246=>state.Pets.Count(pet=>pet.Lv>=e.Counts.ElementAtOrDefault(1)),
                251=>_tourTable.Areas.Select(a=>a.Rare).Distinct().Sum(rare=>(long)p.GetTask(TaskGroup,PetTourTable.TaskCompleteNumOff+rare)),
                252=>p.GetTask(TaskGroup,PetTourTable.TaskCompleteNumOff+e.Counts.ElementAtOrDefault(1)),
                _=>0
            };
            SetPetProgress(p,e,count);
        }
        foreach(int id in _weeklyPetMissions)
        {
            var e=_petMissions[id];if(e.AchieveType!=9)continue;
            int complete=e.Counts.Skip(1).Count(other=>_petMissions.TryGetValue(other,out var entry)
                &&MissionFeature.ProgressOf(p.GetTask(18,other))>=entry.RequiredCount(true));
            SetPetProgress(p,e,complete);
        }
    }
    private bool TryPetChange(ClientSession session,Player p,CafePetState state,Action change)
    {
        lock(p)
        {
            var before=new Dictionary<uint,int>(p.Tasks);using var mutation=new ActivityMutation(p);
            try{RefreshPetWeek(p,Clock());change();RefreshPetDerived(p,state,Clock());_ctx.Store.SaveRequired(p);mutation.Commit();}
            catch(Exception ex){Log.Warn($"[cafe-pet] 操作未保存，已回退：{ex.Message}");return false;}
            var tasks=p.Tasks.Where(t=>!before.TryGetValue(t.Key,out int v)||v!=t.Value).ToList();
            if(tasks.Count>0)GameNotify.PushTaskValues(session,tasks);return true;
        }
    }
    private void OnLockPet(ClientSession session,Player p,CafePetState state,JsonObject req)
    {
        int uid=ReadInt(req["nIndex"],0);var pet=state.Pet(uid);
        if(pet is null||req["isLock"] is not JsonValue value||!value.TryGetValue<bool>(out bool locked)){PetError(session);return;}
        if(!TryPetChange(session,p,state,()=>{pet.Locked=locked;state.Write(p);})){PetError(session);return;}
        PushUpdatePet(_ctx.LuaCalls,session,new[]{pet});Reply(session,"LockOnePet",new JsonObject{["nIndex"]=uid,["isLock"]=locked});
    }
    private void OnClaimPetMission(ClientSession session,Player p,CafePetState state,JsonObject req)
    {
        int id=ReadInt(req["nId"],0);if(!_petMissions.TryGetValue(id,out var entry)){PetError(session);return;}
        RewardGrantResult granted=new();bool eligible=false;
        if(!TryPetChange(session,p,state,()=>
        {
            RefreshPetDerived(p,state,Clock());int bits=p.GetTask(18,id);
            if(MissionFeature.ClaimedOf(bits)!=0||MissionFeature.ProgressOf(bits)<entry.RequiredCount(true)
                ||entry.PreId>0&&MissionFeature.ClaimedOf(p.GetTask(18,entry.PreId))==0)return;
            p.SetTask(18,id,MissionFeature.ComposeTaskValue(MissionFeature.ProgressOf(bits),1));
            granted=_ctx.Rewards.Grant(p,entry.Rewards,RewardSource.Extra);eligible=true;
        })||!eligible){PetError(session);return;}
        GameNotify.PushRewards(session,p,granted);Reply(session,"GetPetMissionAward",new JsonObject{["nId"]=id});
    }
    private bool PawEligible(Player p,(int[][] Conditions,int Buff,int Language,List<int[]> Items) award)
    {
        if(award.Conditions.Length==0)return false;
        foreach(var c in award.Conditions)
        {
            int have=c[0] switch
            {
                1=>p.GetTask(TaskGroup,1405),
                2=>_table.PetTemplates.Values.Count(t=>t.Type==c[1]&&(p.GetTask(TaskGroup,RikiTaskId(t.Id))&0x7fff)>0),
                3=>(p.GetTask(TaskGroup,RikiTaskId(c[1]))>>15)&0x7fff,
                _=>-1
            };if(have<c[2])return false;
        }return true;
    }
    private void OnClaimPaw(ClientSession session,Player p,CafePetState state,JsonObject req)
    {
        int id=ReadInt(req["Id"],0);if(!_pawAwards.TryGetValue(id,out var award)){PetError(session);return;}
        bool eligible=false;RewardGrantResult granted=new();
        if(!TryPetChange(session,p,state,()=>
        {
            RefreshPetDerived(p,state,Clock());if(p.GetTask(TaskGroup,1450+id)!=0||!PawEligible(p,award))return;
            _ctx.PledgeTimes.Refresh(p,Clock());
            p.SetTask(TaskGroup,1450+id,1);if(award.Buff>0)p.SetTask(TaskGroup,1410+award.Buff,1);
            if(award.Language is >0 and <=30)p.SetTask(TaskGroup,1404,p.GetTask(TaskGroup,1404)|(1<<(award.Language-1)));
            _ctx.PledgeTimes.Refresh(p,Clock());
            granted=_ctx.Rewards.Grant(p,award.Items,RewardSource.Extra);eligible=true;
        })||!eligible){PetError(session);return;}
        GameNotify.PushRewards(session,p,granted);Reply(session,"OnRikiTaskChanged",new JsonObject{["Id"]=id});
    }
    private void RecordPetAdoption(Player player, CafePet pet, long now)
    {
        int task = RikiTaskId((int)pet.TemplateId);
        int previous = player.GetTask(TaskGroup, task);
        player.SetTask(TaskGroup, task, (previous & ~0x7fff) | Math.Min(0x7fff, (previous & 0x7fff) + 1));
        AdvancePetEvent(player, 241, 1, 0, now);
        if (_table.PetTemplates.TryGetValue((int)pet.TemplateId, out var template))
        {
            AdvancePetEvent(player, 242, 1, template.Type, now);
            AdvancePetEvent(player, 243, 1, template.Rare, now);
        }
    }

    private void OnAdoptPetExtended(ClientSession session,Player p,CafePetState state,JsonObject req,long now)
    {
        int boxId=ReadBoxId(req);var box=state.Box(boxId);var pet=box?.Pet;
        if(pet is null||state.Pets.Count>=200||state.NextUid>=int.MaxValue){Reply(session,RspAdoptPet,BuildErrorPayload());return;}
        if(!TryPetChange(session,p,state,()=>
        {
            pet.Uid=(uint)state.NextUid++;pet.Name=SanitizeName(req["name"],pet.Uid);pet.MeetDay=(uint)now;pet.Lv=1;pet.Exp=0;pet.Hot=0;
            state.Pets.Add(pet);box!.Pet=null;box.Type=0;box.Time=0;
            RecordPetAdoption(p, pet, now);
            state.Write(p);
        })){PetError(session);return;}
        Reply(session,RspAdoptPet,new JsonObject{["boxId"]=boxId,["param"]=BuildBoxParam(state),["petInfo"]=pet.ToJson()});
    }
    private void OnGiftPetExtended(ClientSession session,Player p,CafePetState state,JsonObject req)
    {
        var pet=state.Pet(ReadInt(req["uid"],0));var tuple=req["tbItem"] as JsonArray;
        if(pet is null||tuple is null||tuple.Count!=5)return;
        int g=ReadInt(tuple[0],0),d=ReadInt(tuple[1],0),part=ReadInt(tuple[2],0),level=ReadInt(tuple[3],0),n=ReadInt(tuple[4],0);
        var stack=p.Items.FirstOrDefault(i=>i.Genre==g&&i.Detail==d&&i.Particular==part&&i.Level==level);
        var tpl=_ctx.ItemTemplates.Get((uint)g,(uint)d,(uint)part,(uint)level);
        if(g!=GiftGenre||d is not (GiftDetailHot or GiftDetailLove)||n<=0||stack is null||stack.Count<n||!int.TryParse(tpl?.ExtParam1,out int per)||per<=0||(long)per*n>int.MaxValue)return;
        if(!TryPetChange(session,p,state,()=>
        {
            if(d==GiftDetailHot)pet.Hot=(uint)Math.Min(CafeTable.MaxPetHot,(long)pet.Hot+per*n);
            else{var growth=AddLoveExp(pet,per*n);pet.Lv=(uint)growth.Lv;pet.Exp=(uint)growth.Exp;}
            stack.Count-=(uint)n;if(stack.Count==0)p.Items.Remove(stack);
            AdvancePetEvent(p,d==GiftDetailHot?249:248,1,0,Clock());state.Write(p);
        })){PetError(session);return;}
        if(stack.Count==0)GameNotify.PushItemsRemoved(session,new[]{stack});else GameNotify.PushItem(session,stack);
        PushUpdatePet(_ctx.LuaCalls,session,new[]{pet});Reply(session,RspPetGift,new JsonObject{["uid"]=pet.Uid,["tbItem"]=new JsonArray(g,d,part,level,n)});
    }
    private void OnReleasePetExtended(ClientSession session,Player p,CafePetState state,JsonObject req,long now)
    {
        int uid=ReadInt(req["uid"],0);var pet=state.Pet(uid);
        bool touring=_tourTable.Areas.Any(a=>p.GetTask(TaskGroup,PetTourTable.TaskStateOff+a.Index)==PetTourTable.StateRunning
            &&Enumerable.Range(1,3).Any(i=>p.GetTask(TaskGroup,FormationTask(a.Index,i))==uid));
        if(pet is null)return;
        if(pet.Locked||touring){PetError(session);return;}
        int slot=state.InCafe.FindIndex(v=>v==uid);RewardGrantResult granted=new();
        if(!TryPetChange(session,p,state,()=>
        {
            SettleFoodPoints(p,state,now);if(slot>=0)state.InCafe[slot]=0;state.Pets.Remove(pet);
            var gift=_table.GiveBackItemFor((int)pet.Lv);if(gift is not null)granted=_ctx.Rewards.Grant(p,new[]{gift},RewardSource.Extra);
            AdvancePetEvent(p,250,1,0,now);state.Write(p);
        })){PetError(session);return;}
        GameNotify.PushRewards(session,p,granted);var response=new JsonObject{["uid"]=uid};if(slot>=0)response["nIndex"]=slot+1;Reply(session,RspGiveUpPetOwned,response);
    }
}
