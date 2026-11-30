using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

/// <summary>User-authorized local access: activate configured pledge characters and complete their active tasks without claiming stages.</summary>
public sealed class LocalContentOpenFeature : IGameFeature
{
    public string Name => "本地内容开放：全部已配置誓约角色";
    public void Install(GameFeatureContext ctx)
    {
        var table=PledgeTable.Load(Path.GetFullPath(ctx.Options.SettingDirectory));
        ctx.OnPlayerPrepare((session,player)=>{
            lock(player) ActivateConfiguredGirls(player,table,ctx.Store.SaveRequired);
        });
    }

    internal static bool ActivateConfiguredGirls(Player player,PledgeTable table,Action<Player> save)
    {
        bool had=player.Extra.TryGetValue(PledgeFeature.ExtraKey,out var original);
        if(original is not null and not JsonObject)throw new InvalidDataException("誓约存档结构无效，不能开放角色");
        var source=original as JsonObject;
        if(source is not null&&source["girls"] is not JsonArray)throw new InvalidDataException("誓约角色列表无效");
        var ids=new HashSet<int>();
        if(source?["girls"] is JsonArray existing)
            foreach(var row in existing){
                if(row is not JsonObject girl||girl["girlid"] is not JsonValue value||!value.TryGetValue<int>(out int id)||id<=0||!ids.Add(id))
                    throw new InvalidDataException("誓约角色标识无效或重复");
            }
        var root = source?.DeepClone() as JsonObject ?? new JsonObject { ["girls"] = new JsonArray() };
        var girls = (JsonArray)root["girls"]!;
        bool changed = false;
        foreach (int id in table.AllGirlIds.Where(id => !ids.Contains(id)))
        {
            if (table.Step(id, 1) is null) throw new InvalidDataException("誓约第一阶段配置缺失");
            var girl = new PledgeGirlState { GirlId = id, Step = 1 };
            girl.Tasks.AddRange(PledgeFeature.CompletedTasks(table, id, 1));
            girls.Add(girl.ToJson());
            changed = true;
        }

        foreach (var row in girls.OfType<JsonObject>())
        {
            int id = PledgeTaskState.ReadInt(row["girlid"]);
            int step = PledgeTaskState.ReadInt(row["step"], 1);
            if (table.IsSimple(id) || table.Step(id, step) is null) continue;
            var completed = PledgeFeature.CompletedTasks(table, id, step).ToArray();
            if (completed.Length == 0) continue;
            var oldTasks = row["tasks"] as JsonArray;
            var tasks = new JsonArray();
            foreach (var expected in completed)
            {
                var oldTask = oldTasks?.OfType<JsonObject>()
                    .FirstOrDefault(t => PledgeTaskState.ReadInt(t["id"]) == expected.Id);
                var task = oldTask?.DeepClone() as JsonObject ?? expected.ToJson();
                task["count"] = Math.Max(PledgeTaskState.ReadInt(task["count"]), expected.Count);
                task["status"] = expected.Status;
                tasks.Add(task);
            }
            if (JsonNode.DeepEquals(oldTasks, tasks)) continue;
            row["tasks"] = tasks;
            changed = true;
        }
        if (!changed) return false;
        try{player.Extra[PledgeFeature.ExtraKey]=root;save(player);return true;}
        catch{if(had)player.Extra[PledgeFeature.ExtraKey]=original;else player.Extra.Remove(PledgeFeature.ExtraKey);throw;}
    }
}
