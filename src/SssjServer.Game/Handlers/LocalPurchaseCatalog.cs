using System.Text.RegularExpressions;
using SssjServer.Core;
using SssjServer.Game.Config;
namespace SssjServer.Game.Handlers;

internal sealed record LocalRecharge(int Id,int Kind,int MaxBuy,int[] Base,int[] First,int[] Normal,long Start,long End,int BpId=0,int BpType=-1,int ActiveId=0);
internal sealed record LocalCycle(int Id,int Day,int[][] Awards,int[] Gift);
internal sealed class LocalPurchaseCatalog
{
    internal Dictionary<int,LocalRecharge> Recharges {get;}=new();
    internal List<LocalRecharge> Passes {get;}=new();
    internal Dictionary<int,(long Start,long End)> PassTimes {get;}=new();
    internal Dictionary<int,(int Mode,long Start,long End)> Activities {get;}=new();
    internal List<LocalCycle> Cycles {get;}=new();
    internal Dictionary<int,(int Flag,int Time)> Recruit {get;}=new();
    internal Dictionary<(int Group,int Id),int> CosmeticDuration {get;}=new();
    internal LocalPurchaseCatalog(string directory){
        var t=SettingTable.Load(Path.Combine(directory,"PurchaseIB.txt"))??throw new InvalidDataException("PurchaseIB missing");
        foreach(var r in t.Rows){int id=t.Int(r,"Id");if(id>0)Recharges.Add(id,new(id,t.Int(r,"Type"),t.Int(r,"MaxBuy"),Tuple(t.Str(r,"ServerItem1")),Tuple(t.Str(r,"FirstCharge")),Tuple(t.Str(r,"NormalCharge")),Date(t.Str(r,"StartTime")),Date(t.Str(r,"EndTime")),ActiveId:t.Int(r,"ActiveId")));}
        t=SettingTable.Load(Path.Combine(directory,"BattlePassIB.txt"))??throw new InvalidDataException("BattlePassIB missing");
        foreach(var r in t.Rows){int id=t.Int(r,"Id"),bp=t.Int(r,"BPID");if(id>0&&bp>0)Passes.Add(new(id,0,1,Tuple(t.Str(r,"ServerItem1")),[],[],0,0,bp,t.Int(r,"BpType")));}
        t=SettingTable.Load(Path.Combine(directory,"timelist.txt"));if(t is not null)foreach(var r in t.Rows){int id=t.Int(r,"ID");if(id>0)PassTimes[id]=(Date(t.Str(r,"BuyStartTime")),Date(t.Str(r,"BuyEndTime")));}
        t=SettingTable.Load(Path.Combine(directory,"ActivityList.txt"));if(t is not null)foreach(var r in t.Rows){int id=t.Int(r,"Id"),mode=t.Int(r,"TimeMode");if(id>0)Activities[id]=(mode,mode==1?t.Int(r,"BeginTime")*86400L:Date(t.Str(r,"BeginTime")),mode==1?t.Int(r,"EndTime")*86400L:Date(t.Str(r,"EndTime")));}
        t=SettingTable.Load(Path.Combine(directory,"CycleGiftList.txt"));if(t is not null)foreach(var r in t.Rows){int id=t.Int(r,"Id"),day=t.Int(r,"Day",-1);if(id>0&&day>=0)Cycles.Add(new(id,day,Regex.Matches(t.Str(r,"AwardList"),@"\d+-\d+-\d+-\d+-\d+").Select(m=>m.Value.Split('-').Select(int.Parse).ToArray()).ToArray(),Tuple(t.Str(r,"GiftItem"))));}
        t=SettingTable.Load(Path.Combine(directory,"TenDaysRecruit.txt"));if(t is not null)foreach(var r in t.Rows){int id=t.Int(r,"Id");if(id>0)Recruit[id]=(t.Int(r,"BuyFlagTask",200),t.Int(r,"BuyTimeTask",220));}
        foreach(var (file,group) in new[]{("HeadFrame.txt",11),("Skin.txt",76),("Board.txt",77),("Babble.txt",78)}){
            t=SettingTable.Load(Path.Combine(directory,file));if(t is null)continue;
            foreach(var r in t.Rows){int id=t.Int(r,"ID");if(id>0)CosmeticDuration[(group,id)]=t.Int(r,"Type")==2?t.Int(r,"LimitTime"):0;}
        }
    }
    internal static int[] Tuple(string s)=>Regex.Matches(s??"",@"\d+").Select(m=>int.Parse(m.Value)).ToArray();
    internal static long Date(string s)=>string.IsNullOrWhiteSpace(s)?0:GachaTable.ParseDate(s.Trim('[',']','{','}'));
}
