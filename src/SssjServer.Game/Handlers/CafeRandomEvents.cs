using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

// Explicit local policy: one pending event, guaranteed first eligible query,
// 3600 seconds after completion; no offline accumulation. All rewards are 2500 gold.
internal sealed class CafeRandomEvents
{
    internal const string Key = "cafeRandomEventsLocalV1";
    internal const string Policy = "local-cafe-hourly-gold-v1";
    private readonly GameFeatureContext _ctx;
    private readonly SettingTable? _levels;
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;
    internal CafeRandomEvents(GameFeatureContext ctx)
    {
        _ctx = ctx;
        _levels = SettingTable.Load(Path.Combine(Path.GetFullPath(ctx.Options.SettingDirectory), "NCafeLevels.txt"));
    }
    private bool Unlocked(Player p)
    {
        int level = CafeFeature.ReadState(p).Level;
        return _levels is not null && _levels.Rows.Any(r => _levels.Int(r,"Level") == level
            && _levels.Int(r,"OpenRandomMission") == 1);
    }
    private static long Number(JsonNode? node) => node is JsonValue v
        ? v.TryGetValue<long>(out var n) ? n : v.TryGetValue<int>(out var i) ? i : 0 : 0;
    private static string Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    internal string GmRefresh(Player player)
    {
        if (!Unlocked(player)) throw new ArgumentException("请先提升咖啡馆等级，解锁随机事件。");
        var state = player.Extra.GetValueOrDefault(Key) as JsonObject;
        if (state is not null && Text(state["policy"]) != Policy)
            throw new ArgumentException("当前咖啡馆随机事件的存档格式不受支持。");
        if (state?["pending"] is JsonObject) return "已有待完成的随机事件，已保留原事件。";
        var updated = state?.DeepClone().AsObject() ?? new JsonObject();
        updated["policy"] = Policy;
        updated["nextAt"] = 0;
        player.Extra[Key] = updated;
        return "已清除随机事件的等待时间。请在自己的咖啡馆查看。";
    }
    internal Task Query(ClientSession session, int cmd, JsonNode? param)
    {
        if (session.Tag is not Player p) return Task.CompletedTask;
        var reply = new JsonObject();
        lock(p)
        {
            long now = Clock().ToUnixTimeSeconds();
            string type = Text((param as JsonObject)?["type"]);
            if (type is not ("ShangXian" or "ZhengDian") || !Unlocked(p))
            { _ctx.LuaCalls.CallClient(session,cmd,reply); return Task.CompletedTask; }
            reply["nextTry"] = now + 60;
            using(var tx = new ActivityMutation(p))
            {
                try
                {
                    var state = p.Extra.GetValueOrDefault(Key) as JsonObject;
                    if (state is not null && Text(state["policy"]) != Policy) throw new InvalidOperationException("Unknown cafe policy");
                    if (state?["pending"] is JsonObject pending)
                        reply["random_event_ID"] = pending.DeepClone();
                    else if (now >= Number(state?["nextAt"]))
                    {
                        var girls = p.Girls.Select(g => g.Girlid).Where(i => i > 0).Distinct().ToArray();
                        int kind = Random.Shared.Next(girls.Length > 0 ? 4 : 3);
                        int eventType = kind == 0 ? 2 : kind == 3 ? 1 : 4;
                        int detail = eventType == 1 ? (int)girls[Random.Shared.Next(girls.Length)] : eventType == 4 ? 10 + kind : 0;
                        var ev = new JsonObject { ["ID"] = 910000 + eventType*100 + detail, ["Type"] = eventType,
                            ["Detail"] = detail, ["Plot"] = "nil", ["GDPLN"] = "15-1-1-1-2500",
                            ["EventToken"] = Guid.NewGuid().ToString("N"), ["localPolicy"] = Policy };
                        state = state is null ? new JsonObject() : (JsonObject)state.DeepClone();
                        state["policy"] = Policy; state["pending"] = ev; state["issuedAt"] = now;
                        p.Extra[Key] = state;
                        _ctx.Store.SaveRequired(p);
                        reply["random_event_ID"] = ev.DeepClone();
                    }
                    else reply["nextTry"] = Math.Max(now+60, Number(state?["nextAt"]));
                    tx.Commit();
                }
                catch(Exception e) { reply.Remove("random_event_ID"); reply["nError"] = 1; Log.Warn($"Cafe event query rolled back: {e.Message}"); }
            }
            _ctx.LuaCalls.CallClient(session,cmd,reply);
        }
        return Task.CompletedTask;
    }
    internal Task Complete(ClientSession session, int cmd, JsonNode? param)
    {
        if(session.Tag is not Player p) return Task.CompletedTask;
        var reply = new JsonObject { ["ret"] = false };
        RewardGrantResult? grant = null;
        var changedTasks = new List<KeyValuePair<uint,int>>();
        lock(p)
        {
            using(var tx = new ActivityMutation(p))
            {
                try
                {
                    var state = p.Extra.GetValueOrDefault(Key) as JsonObject;
                    var pending = state?["pending"] as JsonObject;
                    var request = param as JsonObject;
                    if(pending is null && state is not null && Text(state["policy"]) == Policy
                        && Text(request?["EventToken"]).Length == 32
                        && Text(request?["EventToken"]) == Text(state["completedToken"])
                        && Number(request?["ID"]) == Number(state["completedId"]))
                    {
                        reply["ret"] = true; reply["replay"] = true;
                        reply["EventToken"] = Text(state["completedToken"]);
                        reply["nextTry"] = Number(state["nextAt"]);
                        reply["tbReward"] = new JsonArray(new JsonArray(15,1,1,1,2500));
                        tx.Commit();
                        GameNotify.PushMoney(session,p,2);
                        _ctx.LuaCalls.CallClient(session,cmd,reply);
                        return Task.CompletedTask;
                    }
                    if(!Unlocked(p) || state is null || Text(state["policy"]) != Policy || pending is null
                        || Text(request?["EventToken"]) != Text(pending["EventToken"])
                        || Text(pending["EventToken"]).Length != 32 || Number(request?["ID"]) != Number(pending["ID"]))
                        throw new InvalidOperationException("Missing/stale cafe event identity");
                    if(p.GetMoney(2) > int.MaxValue-2500) throw new InvalidOperationException("Cafe gold overflow");
                    grant = _ctx.Rewards.Grant(p, new[] { new[] {15,1,1,1,2500} }, RewardSource.Extra);
                    if(grant.Rewards.Count != 1 || grant.Rewards[0].MoneyId != 2 || grant.Rewards[0].Count != 2500)
                        throw new InvalidOperationException("Unexpected cafe reward mapping");
                    foreach(var entry in _ctx.Missions.Achieve.Values.Where(e => e.AchieveType == 136))
                    {
                        int old = p.GetTask(entry.Group,entry.Id);
                        int value = MissionFeature.ComposeTaskValue(MissionFeature.ProgressOf(old)+1,MissionFeature.ClaimedOf(old));
                        p.SetTask(entry.Group,entry.Id,value);
                        changedTasks.Add(new(Player.ComposeTaskId(entry.Group,entry.Id),value));
                    }
                    var updated = (JsonObject)state.DeepClone();
                    updated.Remove("pending"); updated["nextAt"] = checked(Clock().ToUnixTimeSeconds()+3600);
                    updated["completedToken"] = Text(pending["EventToken"]);
                    updated["completedId"] = Number(pending["ID"]);
                    p.Extra[Key] = updated;
                    _ctx.Store.SaveRequired(p); tx.Commit();
                    reply["ret"] = true; reply["EventToken"] = Text(pending["EventToken"]);
                    reply["nextTry"] = Number(updated["nextAt"]);
                    reply["tbReward"] = new JsonArray(new JsonArray(15,1,1,1,2500));
                }
                catch(Exception e) { grant = null; changedTasks.Clear(); Log.Warn($"Cafe completion rejected/rolled back: {e.Message}"); }
            }
            if(grant is not null) GameNotify.PushRewards(session,p,grant);
            if(changedTasks.Count > 0) GameNotify.PushTaskValues(session,changedTasks);
            _ctx.LuaCalls.CallClient(session,cmd,reply);
        }
        return Task.CompletedTask;
    }
}
