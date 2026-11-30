using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SssjServer.Core;
using SssjServer.Game.Config;
namespace SssjServer.Game.Handlers;
public sealed partial class CafeBizFeature
{
    internal const string StaffCarryKey="cafeStaffRewardRemainders";
    internal sealed record StaffSkill(int Girl,string Type,int Percent,int[] Guests,string GuestType,int GuestPercent);
    internal readonly Dictionary<int,StaffSkill> StaffSkills=new();
    private readonly Dictionary<int,int> _staffMoodRates=new();
    private void LoadStaffSkills(string settings)
    {
        var table=SettingTable.Load(Path.Combine(settings,"VigorAttribute.txt"));if(table is null)return;
        foreach(var row in table.Rows)
        {
            int id=table.Int(row,"GirlId");if(id<=0)continue;
            StaffSkills[id]=new(id,table.Str(row,"AttriType"),Math.Max(0,table.Int(row,"AttriNum")),
                Regex.Matches(table.Str(row,"GuestId"),@"\d+").Select(m=>int.Parse(m.Value)).ToArray(),table.Str(row,"AttriGuestType"),Math.Max(0,table.Int(row,"AttriPlus")));
        }
        var levels=SettingTable.Load(Path.Combine(settings,"NCafeLevels.txt"));
        if(levels is not null)foreach(var row in levels.Rows)_staffMoodRates[levels.Int(row,"Level")]=levels.Int(row,"ReduceVigor");
    }
    private static int StaffSlot(string type)=>type switch{"AddCoin"=>0,"AddCoffeeCoin"=>1,"AddHot"=>2,_=>-1};
    internal JsonObject? PlanStaffBonus(ClientSession session,Player player,CafeFeature.CafeState state,int guest,long time,int[] basic,int[] extra)
    {
        var content=CafeFeature.ReadContent(player,state,_cafe,CafeFeature.CafeDayIndex(DateTimeOffset.FromUnixTimeSeconds(time)));
        int[] percentages=[0,0,0];
        foreach(var assignment in content.AreaGirls.ElementAtOrDefault(CafeFeature.AreaIndexCafe)??[])
        {
            var girl=player.GetGirl((uint)assignment.GirlId);
            if(girl is null||girl.Moodvalue==0||GirlTrainFeature.GetVar(player,girl.Girlid,GirlTrainFeature.VarTrainPos)>0
                ||!StaffSkills.TryGetValue(assignment.GirlId,out var skill))continue;
            // Online mood may be due for an update before the drink callback.
            // Offline mood follows the existing saved-mood policy, without a second drain.
            if(GirlMoodRecovery.IsInCafe(session,player))
            {
                long clock=player.GetTask(41,10000+assignment.GirlId);
                int rate=Math.Max(0,ReadStaffMoodRate(state.Level));
                if(clock>0&&time>=clock&&(time-clock)*rate/3600>=girl.Moodvalue)continue;
            }
            int slot=StaffSlot(skill.Type);if(slot>=0)percentages[slot]+=skill.Percent;
            slot=StaffSlot(skill.GuestType);if(slot>=0&&skill.Guests.Contains(guest))percentages[slot]+=skill.GuestPercent;
        }
        if(percentages.All(p=>p==0))return null;
        var carry=(player.Extra.GetValueOrDefault(StaffCarryKey) as JsonObject)?.DeepClone().AsObject()??new JsonObject();
        for(int slot=0;slot<3;slot++)
        {
            if(percentages[slot]==0)continue;
            foreach(var (prefix,values) in new[]{("base",basic),("extra",extra)})
            {
                string key=prefix+":"+slot;int remainder=Math.Clamp(ReadInt(carry[key]),0,99);
                long scaled=checked((long)values[slot]*percentages[slot]+remainder);
                values[slot]=checked(values[slot]+(int)(scaled/100));carry[key]=scaled%100;
            }
        }
        return carry;
    }
    private int ReadStaffMoodRate(int level)=>_staffMoodRates.GetValueOrDefault(level);
}
