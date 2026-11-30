using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

/// <summary>Local activity hub: paid escort activation, matrix and anniversary rewards.</summary>
public sealed class ActivityHubFeature : IGameFeature, IGamePulseFeature
{
    internal const string Key="activityHubV1";
    private GameFeatureContext _ctx=null!;
    private ActivityHubTable _table=null!;
    internal Func<DateTimeOffset> Clock {get;set;}=()=>DateTimeOffset.UtcNow;
    private readonly Dictionary<ulong,long> _pulse=new();
    public string Name=>"活动页护航本地激活、沙盘与营业感谢祭";
    internal static DateTimeOffset BusinessTime(DateTimeOffset now)=>now.ToOffset(TimeSpan.FromHours(8)).AddHours(-4);
    internal static int DateKey(DateTimeOffset now)=>int.Parse(BusinessTime(now).ToString("yyyyMMdd"));
    public void Install(GameFeatureContext ctx)
    {
        _ctx=ctx;_table=ActivityHubTable.Load(Path.GetFullPath(ctx.Options.SettingDirectory));
        ctx.MapLuaCall(387,Buy);ctx.MapLuaCall(386,RecruitAward);
        ctx.MapFunction("HalfYearFestivalGetAward",FestivalAward);
        ctx.AddFunctionCoHandler("NormalActivityGetAward",MatrixRequest);
        ctx.OnPlayerPrepare((_,p)=>Prepare(null,p));
    }
    public void OnPlayerPulse(ClientSession session,Player player)
    {
        long now=Clock().ToUnixTimeSeconds();
        if(_pulse.TryGetValue(player.Roleid,out long previous) && now>=previous && now-previous<30)return;
        _pulse[player.Roleid]=now;Prepare(session,player);
    }
    private static int Read(JsonNode? n,int fallback=-1)=>n is JsonValue v && v.TryGetValue<int>(out int x)?x:fallback;
    private JsonObject Root(Player p)
    {
        if(!p.Extra.TryGetValue(Key,out var n))return new();
        return n is JsonObject o?(JsonObject)o.DeepClone():throw new InvalidDataException("Invalid activity state");
    }
    private void Calendar(Player p)
    {
        var root=Root(p);int today=DateKey(Clock()),last=Read(root["day"],0),total=p.GetTask(1,2001);
        if(last==0 && total==0)total=1;
        else if(last>0 && today>last)total=checked(total+1);
        if(today>=last)root["day"]=today;
        p.SetTask(1,2001,total);
        if(p.GetTask(73,600)!=0 && _table.RecruitDays.Count==15)
        {
            int seen=Read(root["escortDay"],0),days=Read(root["escortLogins"],0);
            if(seen==0)
            {
                days=Math.Max(1,days);
                foreach(var r in _table.RecruitDays.Values)
                    if(RecruitFlag(p,r.Day)>0)days=Math.Max(days,r.Day);
            }
            else if(today>seen)days=Math.Min(15,days+1);
            if(today>=seen)root["escortDay"]=today;
            root["escortLogins"]=days;
            foreach(var r in _table.RecruitDays.Values)
                if(r.Day<=days && RecruitFlag(p,r.Day)==0)SetRecruitFlag(p,r.Day,1);
        }
        if(!JsonNode.DeepEquals(p.Extra.GetValueOrDefault(Key),root))p.Extra[Key]=root;
        SyncMatrixProgress(p);
    }
    private static int RecruitFlag(Player p,int day)=>(int)((uint)p.GetTask(73,700)>>((day-1)*2))&3;
    private static void SetRecruitFlag(Player p,int day,int value)
    {
        int shift=(day-1)*2;uint bits=(uint)p.GetTask(73,700);bits=(bits&~(3u<<shift))|((uint)value<<shift);p.SetTask(73,700,(int)bits);
    }
    private void SyncMatrixProgress(Player p)
    {
        if(!_table.Matrices.TryGetValue(0,out var all))return;
        foreach(int id in all.Missions)
        {
            var e=_ctx.Missions.GetAchieveOther(id);if(e is null)continue;
            int progress=MissionFeature.ProgressOf(p.GetTask(18,id));
            progress=Math.Max(progress,MissionFeature.DerivedProgress(p,e));
            if(e.AchieveType==2 && e.Counts.Count>=4)
                progress=Math.Max(progress,MapList.PassCount(p.GetLevelStar(MapList.MapId(e.Counts[0],e.Counts[1],e.Counts[2]))));
            if(e.AchieveType==79)progress=Math.Max(progress,p.GetTask(CafeFeature.LevelTaskGroup,CafeFeature.LevelTaskId));
            if(e.AchieveType==75)progress=Math.Max(progress,CafeFeature.ReadState(p).Comfort);
            if(e.AchieveType==85 && e.Counts.Count>=2)progress=Math.Max(progress,p.Girls.Count(g=>g.Level>=e.Counts[1]));
            p.SetTask(18,id,MissionFeature.ComposeTaskValue(progress,MissionFeature.ClaimedOf(p.GetTask(18,id))));
        }
    }
    private bool Complete(Player p,int id)
    {
        var e=_ctx.Missions.GetAchieveOther(id);
        return e is not null && p.Level>=e.Level && MissionFeature.ProgressOf(p.GetTask(18,id))>=e.RequiredCount(true);
    }
    private void Prepare(ClientSession? session,Player p)
    {
        lock(p)
        {
            using var tx=new ActivityMutation(p);var tasks=new Dictionary<uint,int>(p.Tasks);
            var old=p.Extra.GetValueOrDefault(Key)?.DeepClone();
            try
            {
                Calendar(p);var changes=p.Tasks.Where(k=>tasks.GetValueOrDefault(k.Key)!=k.Value).ToArray();
                if(changes.Length>0 || !JsonNode.DeepEquals(old,p.Extra.GetValueOrDefault(Key)))_ctx.Store.SaveRequired(p);
                tx.Commit();if(session is not null && changes.Length>0)
                {
                    GameNotify.PushTaskValues(session,changes);
                    _ctx.LuaCalls.CallClientFunction(session,"NormalActivityMsg",new JsonObject {["syncOnly"]=true});
                }
            }
            catch(Exception e){Log.Warn($"Activity calendar left unchanged: {e.Message}");}
        }
    }
    private Task Run(ClientSession session,Player p,JsonObject reply,Func<RewardGrantResult?> change,int? command=null,string function="NormalActivityMsg")
    {
        lock(p)
        {
            var tasks=new Dictionary<uint,int>(p.Tasks);RewardGrantResult? granted=null;bool success=false;
            using(var tx=new ActivityMutation(p))
            {
                try{Calendar(p);granted=change();_ctx.Store.SaveRequired(p);tx.Commit();success=true;}
                catch(Exception e){Log.Warn($"Activity transaction rejected/rolled back: {e.Message}");}
            }
            if(success)
            {
                var changes=p.Tasks.Where(t=>tasks.GetValueOrDefault(t.Key)!=t.Value).ToArray();
                if(changes.Length>0)GameNotify.PushTaskValues(session,changes);
                if(granted is not null)GameNotify.PushRewards(session,p,granted);
            }
            else
            {
                reply["nError"]=1;reply["Error"]=1;
                if(Read(reply["nType"])==6)
                {
                    var authoritative=Enumerable.Range(200,7).Select(id=>new KeyValuePair<uint,int>(Player.ComposeTaskId(25,id),p.GetTask(25,id)))
                        .Concat(Enumerable.Range(201,9).Select(id=>new KeyValuePair<uint,int>(Player.ComposeTaskId(27,id),p.GetTask(27,id))));
                    GameNotify.PushTaskValues(session,authoritative.ToArray());
                }
            }
            if(command is int cmd)_ctx.LuaCalls.CallClient(session,cmd,reply);
            else _ctx.LuaCalls.CallClientFunction(session,function,reply);
            return Task.CompletedTask;
        }
    }
    private RewardGrantResult Grant(Player p,IEnumerable<int[]> awards)
    {
        var granted=_ctx.Rewards.Grant(p,awards,RewardSource.Extra);
        if(p.Money.Values.Any(v=>v<0))throw new OverflowException("Activity reward exceeds currency capacity");
        return granted;
    }
    private Task Buy(ClientSession session,int cmd,JsonNode? parameter)
    {
        if(session.Tag is not Player p)return Task.CompletedTask;
        var o=parameter as JsonObject;int id=Read(o?["nId"]);var reply=new JsonObject {["nId"]=id,["localPurchase"]=true};
        return Run(session,p,reply,()=>
        {
            if(id!=149 || _table.RecruitDays.Count!=15)throw new InvalidDataException("Unknown escort plan");
            if(p.GetTask(73,600)==0)
            {
                long age=Clock().ToUnixTimeSeconds()-(long)p.RegisterTime;
                if(age<0 || age>=30*86400)throw new InvalidDataException("Escort purchase window has ended");
                p.SetTask(73,600,1);p.SetTask(73,650,checked((int)Clock().ToUnixTimeSeconds()));Calendar(p);
            }
            return null;
        },cmd);
    }
    private Task RecruitAward(ClientSession session,int cmd,JsonNode? parameter)
    {
        if(session.Tag is not Player p)return Task.CompletedTask;
        var o=parameter as JsonObject;int id=Read(o?["nId"]),day=Read(o?["nIdx"]);
        var reply=new JsonObject {["nId"]=id,["nIdx"]=day};
        return Run(session,p,reply,()=>
        {
            if(id!=149 || !_table.RecruitDays.TryGetValue(day,out var row) || p.GetTask(73,600)==0)throw new InvalidDataException("Inactive escort reward");
            int flag=RecruitFlag(p,day);
            if(flag==2){reply["tbAward"]=new JsonArray();return null;}
            if(flag!=1)throw new InvalidDataException("Escort login requirement not met");
            SetRecruitFlag(p,day,2);var granted=Grant(p,row.Awards);reply["tbAward"]=ToJsonAwards(granted);return granted;
        },cmd);
    }
    private Task FestivalAward(ClientSession session,string function,JsonNode? parameter)
    {
        if(session.Tag is not Player p)return Task.CompletedTask;
        int id=Read((parameter as JsonObject)?["AwardId"]);
        var reply=new JsonObject {["AwardId"]=new JsonArray()};
        return Run(session,p,reply,()=>
        {
            if(!_table.Festivals.TryGetValue(id,out var row) || p.Level<row.Level || p.GetTask(1,2001)<row.Days)throw new InvalidDataException("Festival requirement not met");
            if(p.GetTask(67,id)>0)return null;
            var granted=Grant(p,row.Awards);p.SetTask(67,id,1);reply["AwardId"]=new JsonArray(id);reply["tbAward"]=ToJsonAwards(granted);return granted;
        },function:function);
    }
    private Task<bool> MatrixRequest(ClientSession session,string function,JsonNode? parameter)
    {
        if(parameter is not JsonObject o || Read(o["nActivityId"])!=20 || session.Tag is not Player p)return Task.FromResult(false);
        bool click=o["bClickTarget"] is JsonValue b && b.TryGetValue<bool>(out bool value) && value;
        var reply=new JsonObject {["nType"]=6,["tbReward"]=new JsonArray()};
        Run(session,p,reply,()=>
        {
            if(!_table.Matrices.TryGetValue(0,out var all) || all.Missions.Count!=9)throw new InvalidDataException("Missing matrix configuration");
            if(click)
            {
                int id=Read(o["nId"]),index=all.Missions.IndexOf(id);
                if(index<0 || !Complete(p,id))throw new InvalidDataException("Matrix task incomplete");
                p.SetTask(27,201+index,1);return null;
            }
            int selection=Read(o["nIndex"]);
            if(!_table.Matrices.TryGetValue(selection,out var row))throw new InvalidDataException("Unknown matrix reward");
            if(p.GetTask(25,200+selection)>0)return null;
            if(row.Missions.Any(id=>!Complete(p,id) || p.GetTask(27,201+all.Missions.IndexOf(id))!=1))throw new InvalidDataException("Matrix cells are not unlocked");
            p.SetTask(25,200+selection,1);var granted=Grant(p,row.Awards);reply["tbReward"]=ToJsonAwards(granted);return granted;
        });
        return Task.FromResult(true);
    }
    private static JsonArray ToJsonAwards(RewardGrantResult granted)
    {
        var result=new JsonArray();foreach(var a in granted.Rewards)result.Add(new JsonArray((int)a.Genre,(int)a.Detail,(int)a.Particular,(int)a.Level,(int)a.Count));return result;
    }
}
