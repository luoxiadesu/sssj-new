namespace SssjServer.Game.Config;

internal sealed class ActivityHubTable
{
    internal sealed record Recruit(int Day,int BuyTask,int TimeTask,int AwardTask,List<int[]> Awards);
    internal sealed record Festival(int Id,int Days,int Level,List<int[]> Awards);
    internal sealed record Matrix(int Index,List<int> Missions,List<int[]> Awards);
    internal readonly Dictionary<int,Recruit> RecruitDays=new();
    internal readonly Dictionary<int,Festival> Festivals=new();
    internal readonly Dictionary<int,Matrix> Matrices=new();
    internal static ActivityHubTable Load(string directory)
    {
        var result=new ActivityHubTable();
        var recruits=SettingTable.Load(Path.Combine(directory,"TenDaysRecruit.txt"));
        if(recruits is not null)foreach(var row in recruits.Rows)
        {
            int day=recruits.Int(row,"Day");if(recruits.Int(row,"Id")!=149 || day is <1 or >15)continue;
            var r=new Recruit(day,recruits.Int(row,"BuyFlagTask"),recruits.Int(row,"BuyTimeTask"),recruits.Int(row,"AwardFlagTask"),Awards(recruits.Str(row,"Reward")));
            if(r.BuyTask==600 && r.TimeTask==650 && r.AwardTask==700 && r.Awards.Count>0)result.RecruitDays[day]=r;
        }
        var festival=SettingTable.Load(Path.Combine(directory,"HalfYearFestival.txt"));
        if(festival is not null)foreach(var row in festival.Rows)
        {
            int id=festival.Int(row,"Id");if(id<=0)continue;
            var r=new Festival(id,festival.Int(row,"DayNum"),festival.Int(row,"LevelLimit"),Awards(festival.Str(row,"Awards")));
            if(r.Days>0 && r.Level>0 && r.Awards.Count>0)result.Festivals[id]=r;
        }
        var matrix=SettingTable.Load(Path.Combine(directory,"SodukuActivity.txt"));
        if(matrix is not null)foreach(var row in matrix.Rows)
        {
            if(matrix.Int(row,"Id")!=20)continue;int index=matrix.Int(row,"Index");if(index is <0 or >6)continue;
            var ids=PartsRefitTable.ParseDashInts(matrix.Str(row,"AchievementList"));
            var awards=Awards(matrix.Str(row,"Reward"));
            if(ids.Count==(index==0?9:3) && ids.Distinct().Count()==ids.Count && awards.Count>0)result.Matrices[index]=new(index,ids,awards);
        }
        return result;
    }
    internal static List<int[]> Awards(string text)
    {
        var result=new List<int[]>();
        if(!text.StartsWith('[') || !text.EndsWith(']'))return result;
        foreach(string item in text[1..^1].Split(','))
        {
            var fields=item.Trim().Split('-');var tuple=new int[5];if(fields.Length!=5)return new();
            for(int i=0;i<5;i++)if(!int.TryParse(fields[i],out tuple[i]) || tuple[i]<=0)return new();
            result.Add(tuple);
        }
        return result;
    }
}
