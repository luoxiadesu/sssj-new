using System.Collections.Concurrent;
using SssjServer.Game.Config;
namespace SssjServer.Game.Handlers;
internal static class CafePetBuffEffects
{
    private sealed record Buff(int Id,int Type,int Weight,int Param);
    private static readonly ConcurrentDictionary<string,Buff[]> Cache=new(StringComparer.OrdinalIgnoreCase);
    private static Buff[] Rows(string directory)
    {
        if(string.IsNullOrWhiteSpace(directory))return [];
        return Cache.GetOrAdd(Path.GetFullPath(directory),dir=>
        {
            var t=SettingTable.Load(Path.Combine(dir,"BuffList.txt"));
            return t is null?[]:t.Rows.Where(r=>t.Int(r,"System")==1)
                .Select(r=>new Buff(t.Int(r,"Id"),t.Int(r,"BuffType"),t.Int(r,"Weight"),t.Int(r,"Param1"))).ToArray();
        });
    }
    private static int Parameter(Player p,string directory,int type)
        =>Rows(directory).Where(b=>b.Type==type&&p.GetTask(49,1410+b.Id)==1).OrderByDescending(b=>b.Weight).ThenBy(b=>b.Id).FirstOrDefault()?.Param??0;
    internal static long TourSeconds(Player p,string directory,int hours)
        =>Math.Max(1,(long)hours*3600-Enumerable.Range(5,3).Sum(type=>(long)Math.Max(0,Parameter(p,directory,type))*60));
    internal static int PledgeRate(Player p,string directory,string taskType)
    {
        int type=taskType switch{"GreeterTime"=>2,"RestTime"=>3,"CafeTime"=>4,_=>0};
        return type==0?100:Math.Max(100,Parameter(p,directory,type));
    }
}
