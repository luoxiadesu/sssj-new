using SssjServer.Game.Config;
namespace SssjServer.Game.Handlers;

internal static class DailyMissionCalendar
{
    internal const int DateTask=30002;
    internal static List<(uint Id,int Value)> Ensure(Player player,MissionTable table,DateTimeOffset now)
    {
        int today=ActivityHubFeature.DateKey(now),last=player.GetTask(5,DateTask);
        var changed=new List<(uint,int)>();
        if(today<=last)return changed;
        void Set(int group,int id,int value)
        {
            if(player.GetTask(group,id)==value)return;
            player.SetTask(group,id,value);changed.Add((Player.ComposeTaskId(group,id),value));
        }
        // Adopt existing progress on upgrade. Later business days reset daily tasks only.
        if(last>0)
        {
            var record=MissionFeature.ReadRecord(player);
            foreach(var row in table.Daily.Values.Where(r=>r.Type is 0 or 1 && r.WeekClear==0))
            {Set(row.Group,row.Id,0);record.Claimed("mission").Remove(row.Id);}
            Set(5,MissionFeature.ActivePointTaskId,0);Set(5,MissionFeature.PointAwardTaskId,0);
            record.Flags("activePoint").Clear();MissionFeature.WriteRecord(player,record);
        }
        Set(5,DateTask,today);return changed;
    }
}
