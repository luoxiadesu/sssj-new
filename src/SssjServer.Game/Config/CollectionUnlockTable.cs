using System.Text.Json.Nodes;
namespace SssjServer.Game.Config;

public sealed class CollectionUnlockTable
{
    public sealed record Entry(string Kind,int Id,int Group,int Task,int Duration=0);
    internal const string LegacyKey="collectionLegacyItems20261110";
    private readonly Dictionary<(string,int),Entry> _entries=new();
    private readonly Dictionary<(uint,uint,uint,uint),Entry> _items=new();
    internal Func<long> Clock {get;set;}=()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public IReadOnlyCollection<Entry> Entries=>_entries.Values;
    internal IReadOnlyDictionary<(uint,uint,uint,uint),Entry> Items=>_items;
    public Entry? Get(string kind,int id)=>_entries.GetValueOrDefault((kind,id));
    public Entry? ForItem(ItemTemplate? t)=>t is null?null:_items.GetValueOrDefault((t.G,t.D,t.P,t.L));
    public static CollectionUnlockTable Load(string directory,ItemBaseTable templates)
    {
        var result=new CollectionUnlockTable();
        foreach(var (file,kind,column,group,offset) in new[]{("MainOrnament.txt","theme","id",87,0),("MainSkinBg.txt","background","id",87,2000),("Emoji.txt","emoji","ID",98,0),("HeadFrame.txt","head","ID",11,0),("Skin.txt","skin","ID",76,0),("Board.txt","board","ID",77,0),("Babble.txt","bubble","ID",78,0)})
        {
            var t=SettingTable.Load(Path.Combine(directory,file));if(t is null)continue;
            foreach(var r in t.Rows){int id=t.Int(r,column);if(id<=0)continue;int duration=t.Int(r,"Type")==2?t.Int(r,"LimitTime"):0;
                if(duration<0)throw new InvalidDataException("Invalid collection duration");result._entries[(kind,id)]=new(kind,id,group,id+offset,duration);}
        }
        foreach(var t in templates.All)
        {
            string? kind=t.ClassName switch{"ItemDecorateAuto"=>"theme","ItemBackGroundAuto"=>"background","ItemEmojiAuto"=>"emoji","ItemHeadFrameAuto"=>"head","ItemVisitingCardAuto"=>"skin","ItemPlayerListSkinAuto"=>"board","ItemChatBubbleAuto"=>"bubble",_=>null};
            if(kind is null)continue;int id=kind=="emoji"?(int)t.D:int.TryParse(t.ExtParam1,out int n)?n:0;
            if(result.Get(kind,id) is not {} e)continue; // Obsolete item templates without a selectable cosmetic remain untouched.
            result._items[(t.G,t.D,t.P,t.L)]=e;
        }
        return result;
    }
    public bool Owned(Player p,Entry e,long now)
    {
        if((e.Kind is "theme" or "background" or "head")&&e.Id==1)return true;
        if(e.Kind=="emoji"&&e.Id<=22)return true;
        int value=p.GetTask(e.Group,e.Task);
        if(e.Kind=="theme")return value>0&&p.GetTask(87,20000+e.Id)>=0;
        return e.Duration>0?value>0&&(long)value+e.Duration>now:value>0;
    }
    internal void Grant(Player p,Entry e,int count,long now,RewardGrantResult result)
    {
        if(count<=0||now<=0||now>int.MaxValue)throw new InvalidDataException("Invalid collection grant");
        int old=p.GetTask(e.Group,e.Task);
        long value=e.Duration>0?checked(Math.Max(now,old>0?(long)old+e.Duration:0)+(long)(count-1)*e.Duration):old>0?old:now;
        Set(p,result,e.Group,e.Task,checked((int)value));
        if(e.Kind=="theme")Set(p,result,87,20000+e.Id,0); // Actual client: >=0 means permanent.
    }
    private static void Set(Player p,RewardGrantResult r,int group,int id,int value)
    {
        if(p.GetTask(group,id)==value&&p.Tasks.ContainsKey(Player.ComposeTaskId(group,id)))return;
        p.SetTask(group,id,value);r.NoteTask(Player.ComposeTaskId(group,id),value);
    }
    internal bool Restore(Player p,long now,ItemBaseTable templates)
    {
        bool changed=false;var result=new RewardGrantResult();
        if(Get("theme",1) is {} theme)Grant(p,theme,1,now,result);
        if(Get("head",1) is {} head)Grant(p,head,1,now,result);changed=result.ChangedTasks.Count>0;
        var previous=p.Extra.GetValueOrDefault(LegacyKey) as JsonObject;
        var ledger=previous?.DeepClone().AsObject()??new JsonObject();
        foreach(var item in p.Items.Where(i=>i.Count>0))
        {
            var e=ForItem(templates.Get(item.Genre,item.Detail,item.Particular,item.Level));if(e is null)continue;
            string key=item.Guid.ToString();if(ledger[key] is not null)continue;
            // Existing flags are authoritative; never extend one from an ambiguous old stack.
            if(p.GetTask(e.Group,e.Task)==0)
            {
                long anchor=item.CreateTime>0&&item.CreateTime<=now?item.CreateTime:0;
                if(e.Duration==0)Grant(p,e,1,anchor>0?anchor:now,result);
                else if(anchor>0)
                {
                    long stamp=checked(anchor+(long)(item.Count-1)*e.Duration);
                    Set(p,result,e.Group,e.Task,checked((int)Math.Min(stamp,int.MaxValue-e.Duration)));
                }
            }
            else if(e.Kind=="theme")Set(p,result,87,20000+e.Id,0);
            ledger[key]=item.Count;changed=true;
        }
        if(changed&&ledger.Count>0)p.Extra[LegacyKey]=ledger;
        return changed||result.ChangedTasks.Count>0;
    }
}
