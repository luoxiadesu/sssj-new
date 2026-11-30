using System.Text.Json.Nodes;
using System.Collections.Concurrent;
using System.Globalization;
using SssjServer.Core;
using SssjServer.Game.Config;
using SssjServer.Protocol.GsProto;
namespace SssjServer.Game.Handlers;

/// <summary>Explicit local free fulfilment; never creates or submits a real payment order.</summary>
internal sealed class LocalPurchaseService
{
    internal const string Key="localPurchasesV1";
    readonly GameFeatureContext _ctx;readonly IbShopTable _shop;internal readonly LocalPurchaseCatalog Catalog;
    internal Func<DateTimeOffset> Clock {get;set;}=()=>DateTimeOffset.UtcNow;
    readonly ConcurrentDictionary<ulong,long> _lastPulse=new();
    internal LocalPurchaseService(GameFeatureContext ctx,IbShopTable shop){_ctx=ctx;_shop=shop;Catalog=new(Path.GetFullPath(ctx.Options.SettingDirectory));}
    static int Read(JsonNode? n,int fallback=0)=>n is not null&&int.TryParse(n.ToString(),out int v)?v:fallback;
    static JsonObject Root(Player p)=>p.Extra.TryGetValue(Key,out var n)?n is JsonObject o?(JsonObject)o.DeepClone():throw new InvalidDataException("Invalid purchase state"):new();
    static JsonObject Object(JsonObject root,string key){if(root[key] is null)root[key]=new JsonObject();return root[key] as JsonObject??throw new InvalidDataException("Invalid purchase section");}
    static string Period(int kind,DateTimeOffset now){var d=ActivityHubFeature.BusinessTime(now).DateTime;return kind switch{1=>d.ToString("yyyyMMdd"),2=>$"{ISOWeek.GetYear(d):D4}{ISOWeek.GetWeekOfYear(d):D2}",3=>d.ToString("yyyyMM"),_=>"permanent"};}
    static int Day(DateTimeOffset now)=>checked((int)Math.Floor((now.ToUnixTimeSeconds()+4*3600)/86400d));
    static void Set(Player p,RewardGrantResult rewards,int group,int task,int value){p.SetTask(group,task,value);rewards.NoteTask(Player.ComposeTaskId(group,task),value);}
    internal bool Handles(int type,int id)=>type==2||type==1&&_shop.Get(id)?.IsRealMoney==true;
    internal Task Purchase(ClientSession session,int cmd,int type,int id,JsonObject? param){
        if(session.Tag is not Player p)return Task.CompletedTask;
        lock(p){
            string token=param?["LocalPurchaseToken"]?.ToString()??"";int bp=Read(param?["BPID"]);
            void Fail(int code)=>_ctx.LuaCalls.CallClient(session,cmd,new JsonObject{["Type"]=type,["Id"]=id,["Error"]=code,["localPurchase"]=true,["tbItem"]=new JsonArray()});
            if(token.Length is < 8 or >128||token.Any(char.IsControl)){Fail(20073);return Task.CompletedTask;}
            try{
                using var tx=new ActivityMutation(p);var root=Root(p);var receipts=Object(root,"receipts");
                if(receipts[token] is JsonObject saved){
                    if(Read(saved["Type"])!=type||Read(saved["Id"])!=id||Read(saved["BPID"])!=bp){Fail(20074);return Task.CompletedTask;}
                    _ctx.LuaCalls.CallClient(session,cmd,saved.DeepClone());return Task.CompletedTask;
                }
                long now=Clock().ToUnixTimeSeconds();var grant=new RewardGrantResult();int recordId;int bought;int limit=0;int periodKind=4;int[] item;
                LocalRecharge? recharge=null;IbShopGoods? gift=null;
                if(type==1){
                    gift=_shop.Get(id);if(gift is null||!gift.IsRealMoney){Fail(20074);return Task.CompletedTask;}
                    if(p.Level<gift.Level){Fail(20079);return Task.CompletedTask;}
                    if(!gift.IsOnSaleAt(now)){Fail(20078);return Task.CompletedTask;}
                    item=gift.Gdpl??[];recordId=10000+id;limit=gift.LimitType>0?gift.LimitTimes:0;periodKind=gift.LimitType;
                    if(periodKind is >=1 and <=3)RefreshPeriod(p,root,gift,grant);
                }else if(type==2){
                    if(bp>0)recharge=Catalog.Passes.SingleOrDefault(r=>r.Id==id&&r.BpId==bp);
                    else Catalog.Recharges.TryGetValue(id,out recharge);
                    if(recharge is null){Fail(20074);return Task.CompletedTask;}
                    if(recharge.Start>0&&now<recharge.Start||recharge.End>0&&now>recharge.End){Fail(20078);return Task.CompletedTask;}
                    if(bp>0&&(!Catalog.PassTimes.TryGetValue(bp,out var dates)||
                        bp!=TwinBirthdayPass.Season&&(now<dates.Start||now>=dates.End))){Fail(20078);return Task.CompletedTask;}
                    if(recharge.ActiveId>0){
                        if(!Catalog.Activities.TryGetValue(recharge.ActiveId,out var activity)){Fail(20078);return Task.CompletedTask;}
                        long relative=activity.Mode==1?now-(long)p.RegisterTime:now;
                        if(activity.Start>0&&relative<activity.Start||activity.End>0&&relative>=activity.End){Fail(20078);return Task.CompletedTask;}
                    }
                    item=recharge.Base;recordId=id;limit=recharge.MaxBuy;
                }else{Fail(20074);return Task.CompletedTask;}
                bought=bp>0?PassCount(p,root,bp,recordId):p.GetTask(42,recordId);if(bought<0||limit>0&&bought>=limit){Fail(20075);return Task.CompletedTask;}
                if(item.Length<5||item.Any(v=>v<=0)){Fail(20074);return Task.CompletedTask;}
                var cycle=type==1?Catalog.Cycles.SingleOrDefault(c=>c.Day==0&&c.Gift.SequenceEqual(item.Take(4))):null;
                if(cycle is not null){
                    if((p.GetTask(89,cycle.Id)>>16)>0){Fail(20075);return Task.CompletedTask;}
                    foreach(var award in cycle.Awards)Grant(p,grant,award,now);
                    Object(root,"cycles")[cycle.Id.ToString()]=new JsonObject{["start"]=Day(Clock()),["sent"]=0};Set(p,grant,89,cycle.Id,1<<16);
                }else Grant(p,grant,item,now);
                if(recharge is not null){
                    var bonus=bought==0?recharge.First:recharge.Normal;if(bonus.Length>0)Grant(p,grant,bonus,now);
                    if(bp>0&&recharge.BpType is 0 or 1)Set(p,grant,66,1,bp);
                    if (bp == TwinBirthdayPass.Season)
                    {
                        var tasks = new List<KeyValuePair<uint, int>>();
                        BirthdayProgress.RefreshDerived(_ctx.Missions, p, tasks);
                        foreach (var task in tasks) grant.NoteTask(task.Key, task.Value);
                    }
                }
                Set(p,grant,42,recordId,checked(bought+1));
                if(bp>0){Object(root,"passCounts")[bp+":"+recordId]=bought+1;root["displayPass"]=bp;}
                var reply=new JsonObject{["Type"]=type,["Id"]=id,["BPID"]=bp,["Error"]=0,["localPurchase"]=true,["LocalPurchaseToken"]=token,["tbItem"]=IbShopFeature.BuildItemList(grant)};
                receipts[token]=reply.DeepClone();
                p.Extra[Key]=root;_ctx.Store.SaveRequired(p);tx.Commit();GameNotify.PushRewards(session,p,grant);
                _ctx.LuaCalls.CallClient(session,cmd,reply);
            }catch(Exception e){Log.Warn("[local-iap] fulfilment rolled back: "+e.Message);Fail(20074);}
        }return Task.CompletedTask;
    }
    internal Task BuyPass(ClientSession session,int cmd,JsonNode? request){
        int kind=Read((request as JsonObject)?["Id"],-1);long now=Clock().ToUnixTimeSeconds();
        int bp=Catalog.PassTimes.Where(x=>now>=x.Value.Start&&now<x.Value.End).Select(x=>x.Key).DefaultIfEmpty().Max();
        if (bp == 0 && Catalog.PassTimes.ContainsKey(TwinBirthdayPass.Season)) bp = TwinBirthdayPass.Season;
        var product=Catalog.Passes.SingleOrDefault(x=>x.BpId==bp&&x.BpType==kind);
        if(product is null){_ctx.LuaCalls.CallClient(session,cmd,new JsonObject{["Error"]=20078,["localPurchase"]=true,["tbItem"]=new JsonArray()});return Task.CompletedTask;}
        var parameter=request as JsonObject;var p=new JsonObject{["BPID"]=bp,["LocalPurchaseToken"]=parameter?["LocalPurchaseToken"]?.DeepClone()};
        return Purchase(session,cmd,2,product.Id,p);
    }
    static int PassCount(Player p,JsonObject root,int bp,int id){
        var counts=Object(root,"passCounts");string key=bp+":"+id;
        if(counts[key] is not null)return Read(counts[key]);
        // Existing counts are scoped to the previously owned pass. Never carry them to a new season.
        return p.GetTask(66,1)==bp?p.GetTask(42,id):0;
    }
    void RefreshPeriod(Player p,JsonObject root,IbShopGoods g,RewardGrantResult rewards){
        string id=g.Id.ToString(),today=Period(g.LimitType,Clock());var periods=Object(root,"periods");string last=periods[id]?.ToString()??"";
        if(last.Length>0&&string.CompareOrdinal(today,last)>0)Set(p,rewards,42,10000+g.Id,0);
        if(last.Length==0||string.CompareOrdinal(today,last)>=0)periods[id]=today;
    }
    internal void Pulse(ClientSession session,Player p){long now=Clock().ToUnixTimeSeconds();if(_lastPulse.TryGetValue(p.Roleid,out long old)&&now>=old&&now-old<30)return;_lastPulse[p.Roleid]=now;Refresh(session,p);}
    internal void Refresh(ClientSession? session,Player p){
        lock(p)try{
            var root=Root(p);int day=Day(Clock());var periods=Object(root,"periods");
            var periodic=_shop.All.Where(g=>g.IsRealMoney&&g.LimitType is >=1 and <=3&&(p.GetTask(42,10000+g.Id)>0||periods.ContainsKey(g.Id.ToString()))).ToArray();
            long now=Clock().ToUnixTimeSeconds();int active=Catalog.PassTimes.Where(x=>now>=x.Value.Start&&now<x.Value.End&&Catalog.Passes.Any(p=>p.BpId==x.Key)).Select(x=>x.Key).DefaultIfEmpty().Max();
            if (active == 0 && Catalog.PassTimes.ContainsKey(TwinBirthdayPass.Season)) active = TwinBirthdayPass.Season;
            bool passChanged=active>0&&Read(root["displayPass"])!=active;
            var cycles=Object(root,"cycles");bool due=passChanged||periodic.Any(g=>periods[g.Id.ToString()] is null||string.CompareOrdinal(Period(g.LimitType,Clock()),periods[g.Id.ToString()]!.ToString())>0)
                ||cycles.Any(x=>x.Value is JsonObject plan&&day-Read(plan["start"])>Read(plan["sent"]));
            if(!due)return;using var tx=new ActivityMutation(p);var grant=new RewardGrantResult();var mails=MailFeature.Load(p);var added=new List<MailEntry>();
            if(passChanged){foreach(var product in Catalog.Passes.Where(x=>x.BpId==active))Set(p,grant,42,product.Id,PassCount(p,root,active,product.Id));root["displayPass"]=active;}
            foreach(var g in periodic)RefreshPeriod(p,root,g,grant);
            foreach(var entry in cycles.ToArray()){
                int id=int.Parse(entry.Key);var plan=entry.Value as JsonObject??throw new InvalidDataException("Invalid cycle plan");int elapsed=day-Read(plan["start"]),sent=Read(plan["sent"]);
                var days=Catalog.Cycles.Where(c=>c.Id==id&&c.Day>sent&&c.Day<=elapsed).OrderBy(c=>c.Day).ToArray();
                foreach(var award in days){var mail=new MailEntry{Id=MailFeature.NextId(mails),RecvTime=Clock().ToUnixTimeSeconds(),Title="周期礼包 · 第"+award.Day+"天",Sender="制作人：SteveS，勿擅自转发",Content="已激活的本地周期礼包每日奖励",ExpiryTime=0,Items=award.Awards.Select(a=>a.ToArray()).ToList()};mails.Add(mail);added.Add(mail);sent=award.Day;}
                plan["sent"]=sent;int max=Catalog.Cycles.Where(c=>c.Id==id).Max(c=>c.Day);Set(p,grant,89,id,(sent<max?1<<16:0)|sent);if(sent>=max)cycles.Remove(entry.Key);
            }
            if(added.Count>0)MailFeature.Save(p,mails);p.Extra[Key]=root;_ctx.Store.SaveRequired(p);tx.Commit();
            if(session is not null){GameNotify.PushRewards(session,p,grant);foreach(var mail in added)session.Push(GamePf.AddMailNtf,new AddMailNtf{Mail=MailFeature.BuildMailInfo(mail)});}
        }catch(Exception e){Log.Warn("[local-iap] calendar refresh rolled back: "+e.Message);}
    }
    void Grant(Player p,RewardGrantResult grant,int[] a,long now,int depth=0){
        if(a.Length<5||a.Take(5).Any(v=>v<=0)||depth>8)throw new InvalidDataException("Invalid local reward");
        var t=_ctx.ItemTemplates.Get((uint)a[0],(uint)a[1],(uint)a[2],(uint)a[3]);int n=a[4];string cls=t?.ClassName??"";
        if(cls=="IBGiftAuto"){
            if(!int.TryParse(t!.ExtParam1,out int id)||_ctx.Rewards.Boxes is null||!_ctx.Rewards.Boxes.Has(id))throw new InvalidDataException("Missing gift contents");
            foreach(var entry in _ctx.Rewards.Boxes.Get(id)){
                if(entry.ObtainType!="Fix")throw new InvalidDataException("Non-fixed gift requires original selection");var child=entry.Gdpl.ToArray();child[4]=checked(child[4]*n);Grant(p,grant,child,now,depth+1);
            }return;
        }
        if(cls is "IBAndroidDiamondAuto" or "IBIosDiamondAuto" or "ItemPayDiamondAuto"){_ctx.Rewards.Grant(p,[new[]{15,3,1,1,n}],RewardSource.Extra,grant);return;}
        if(cls=="ItemGiftCoffeeCoinAuto"){_ctx.Rewards.Grant(p,[new[]{15,10,1,1,n}],RewardSource.Extra,grant);return;}
        if(cls is "IBMonthCardAuto" or "IBMonthSubscribeAuto"){
            if(!int.TryParse(t!.ExtParam1,out int days)||days<=0)throw new InvalidDataException("Invalid monthly duration");int task=cls=="IBMonthSubscribeAuto"?3307:36;long expiry=p.GetTask(1,task);
            if(expiry-now>=330*86400L)throw new InvalidDataException("Monthly-card duration limit");Set(p,grant,1,task,checked((int)(Math.Max(expiry,now)+days*86400L*n)));Entitlement(grant,a);return;
        }
        if(_ctx.Rewards.TryGrantCollection(p,grant,(uint)a[0],(uint)a[1],(uint)a[2],(uint)a[3],n,RewardService.FlagNone,now))return;
        if(cls=="BuyRecruitAuto"){
            int id=int.Parse(t!.ExtParam2);var cfg=Catalog.Recruit.GetValueOrDefault(id,(200,220));
            var owned=p.Extra.TryGetValue("localRecruitEntitlementsV1",out var existing)&&existing is JsonObject obj?(JsonObject)obj.DeepClone():new JsonObject();
            owned[id.ToString()]=now;p.Extra["localRecruitEntitlementsV1"]=owned;
            if(p.GetTask(73,cfg.Item1)==0){Set(p,grant,73,cfg.Item1,1);Set(p,grant,73,cfg.Item2,checked((int)now));}Entitlement(grant,a);return;
        }
        if(cls=="ItemBattlePassAuto"){Entitlement(grant,a);return;}
        if (cls == "ItemBoxAuto" && a is [8, 14, TwinBirthdayPass.Season, _, _] &&
            int.TryParse(t!.ExtParam1, out int passBox) && _ctx.Rewards.Boxes is { } boxes && boxes.Has(passBox))
        {
            foreach (var entry in boxes.Get(passBox))
            {
                if (entry.ObtainType != "Fix") throw new InvalidDataException("Invalid pass supply box");
                var child = entry.Gdpl.ToArray();
                child[4] = checked(child[4] * n);
                if (child is [15, 51, 1, 1, var xp])
                {
                    TwinBirthdayPass.AddExperience(p, xp, grant.NoteTask);
                    Entitlement(grant, child);
                }
                else Grant(p, grant, child, now, depth + 1);
            }
            return;
        }
        _ctx.Rewards.Grant(p,[a],RewardSource.Extra,grant);
    }
    static void Entitlement(RewardGrantResult grant,int[] a)=>grant.AddReward(new((uint)a[0],(uint)a[1],(uint)a[2],(uint)a[3],(uint)a[4],RewardService.FlagNone,0,0,"本地权益"));
}
