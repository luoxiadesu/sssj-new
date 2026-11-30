using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;
using SssjServer.Protocol.GsProto;

namespace SssjServer.Game.Handlers;

public sealed class RikiCardFeature : IGameFeature
{
    public string Name => "角色卡图鉴同步（RikiList/RikiData）";
    public void Install(GameFeatureContext ctx)
    {
        var table = ctx.Rewards.RikiCards!;
        ctx.MapFunction("ClaimLocalRikiStory", (session, function, request) =>
        {
            if (session.Tag is not Player player) return Task.CompletedTask;
            int.TryParse((request as JsonObject)?["id"]?.ToString(), out int id);
            void Reply(bool ok) => ctx.LuaCalls.CallClientFunction(session, function, new JsonObject { ["Id"] = id, ["ok"] = ok });
            lock (player)
            {
                if (!table.CanClaimStory(id)) { Reply(false); return Task.CompletedTask; }
                if (player.GetTask(53, id) != 1)
                {
                    using var mutation = new ActivityMutation(player);
                    try
                    {
                        player.SetTask(53, id, 1);
                        ctx.Store.SaveRequired(player);
                        mutation.Commit();
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("[riki-story] Claim rolled back: " + ex.Message);
                        Reply(false);
                        return Task.CompletedTask;
                    }
                }
                session.Push(SssjServer.Protocol.Pf.RikiData, new RikiData { Rikiid = (uint)id });
                Reply(true);
            }
            return Task.CompletedTask;
        });
        ctx.OnPlayerPrepare((session, player) =>
        {
            if (table.SyncOwned(player, ctx.CharacterCards)) ctx.Store.Save(player);
        });
        ctx.OnPlayerLogin((session, player) =>
        {
            var list = new RikiList();
            foreach (uint id in table.OwnedIds(player)) list.Rikidata.Add(new RikiData { Rikiid = id });
            session.Push(SssjServer.Protocol.Pf.RikiList, list);
        });
    }
}
