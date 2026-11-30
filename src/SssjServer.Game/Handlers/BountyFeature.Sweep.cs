using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

public sealed partial class BountyFeature
{
    private const string SweepFunction = "PhoneBountySweep";
    private const string SweepReceipts = "phoneBountySweepReceipts";
    private const int SweepReceiptLimit = 32;

    private void InstallSweep(GameFeatureContext context)
    {
        if (context.Options.ServerName != PhoneGrindSettings.PhoneServerName) return;
        context.MapFunction(SweepFunction, SweepBounty);
        context.OnPlayerLogin((session, player) => context.LuaCalls.CallClientFunction(session, SweepFunction, new
        {
            enabled = true,
            roleId = player.Roleid,
            spendVigour = context.Options.SpendVigour
        }));
    }

    private Task SweepBounty(ClientSession session, string _, JsonNode? param)
    {
        if (session.Tag is not Player player || param is not JsonObject request ||
            request["id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var id) ||
            string.IsNullOrEmpty(id) || id.Length > 64) return Task.CompletedTask;

        lock (player)
        {
            int activity = Int(request, "activity");
            int difficulty = Int(request, "difficulty");
            var receipts = player.Extra.GetValueOrDefault(SweepReceipts) as JsonObject;
            if (receipts?[id] is JsonObject receipt)
            {
                if (Int(receipt, "activity") != activity || Int(receipt, "difficulty") != difficulty)
                    return Reject("这次扫荡的关卡已变更，请重新确认。");
                var replay = receipt.DeepClone().AsObject();
                replay["roleId"] = player.Roleid;
                replay["dailyRemaining"] = player.GetTask(9, 4000 + Int(replay, "eventType"));
                _ctx.LuaCalls.CallClientFunction(session, SweepFunction, replay);
                return Task.CompletedTask;
            }

            var level = _table.Get(activity, difficulty);
            if (level is null || level.Diff > 1 && player.GetTask(9, 100 + level.Id) < level.Diff - 1)
                return Reject("这个材料关难度尚未解锁。");
            if (_attempts.TryGetValue(session, out var attempt) && ReferenceEquals(attempt.Player, player)
                && !attempt.Cancelled && attempt.Reply is null)
                return Reject("请先结束当前悬赏战斗，再使用扫荡。");
            int cost = _ctx.Options.SpendVigour ? level.Cost : 0;
            if (player.Vigour < cost) return Reject($"电力不足，扫荡需要 {cost} 点电力。");

            var rewards = new RewardGrantResult();
            var changes = new List<KeyValuePair<uint, int>>();
            JsonObject result;
            try
            {
                using var mutation = new ActivityMutation(player);
                if (cost > 0 && !player.TrySpendVigour(cost))
                    return Reject($"电力不足，扫荡需要 {cost} 点电力。");

                BountyDaily.Refresh(player, _table, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), changes);
                var sweep = new Attempt
                {
                    Level = level,
                    RandomRewards = _ctx.Rewards.DrawRandom(level.Random, level.DrawCount),
                };
                GrantVictoryRewards(player, sweep, int.MaxValue, null, rewards, changes);
                int clearTask = 100 + level.Id;
                bool firstClear = player.GetTask(9, clearTask) < level.Diff;
                if (firstClear)
                {
                    player.SetTask(9, clearTask, level.Diff);
                    changes.Add(new(Player.ComposeTaskId(9, clearTask), level.Diff));
                }
                RecordBountyClear(player, changes);
                BirthdayProgress.Add(_ctx.Missions, player, 24, cost, changes);
                TwinBirthdayPass.Record(player, 42, 1, changes);

                result = new JsonObject
                {
                    ["id"] = id, ["ok"] = true, ["roleId"] = player.Roleid,
                    ["activity"] = level.Id, ["difficulty"] = level.Diff, ["firstClear"] = firstClear,
                    ["eventType"] = level.EventType,
                    ["dailyRemaining"] = player.GetTask(9, 4000 + level.EventType),
                    ["awards"] = new JsonArray(rewards.ToAwardTuples()
                        .Select(row => (JsonNode)new JsonArray(row.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray())).ToArray()),
                };
                var updated = receipts?.DeepClone().AsObject() ?? new JsonObject();
                updated[id] = result.DeepClone();
                while (updated.Count > SweepReceiptLimit) updated.Remove(updated.First().Key);
                player.Extra[SweepReceipts] = updated;
                _ctx.Store.SaveRequired(player);
                mutation.Commit();
            }
            catch (Exception ex)
            {
                Log.Warn($"[bounty] Failed to save sweep: {ex.Message}");
                return Reject("扫荡未保存，电力和奖励没有变动。请稍后再试。");
            }

            if (cost > 0) GameNotify.PushMoney(session, player, MoneyType.Vigour);
            GameNotify.PushRewards(session, player, rewards);
            GameNotify.PushTaskValues(session, changes);
            if (level.MasterExp > 0) GameNotify.PushLevelExp(session, player);
            _ctx.LuaCalls.CallClientFunction(session, SweepFunction, result);
        }
        return Task.CompletedTask;

        Task Reject(string message)
        {
            _ctx.LuaCalls.CallClientFunction(session, SweepFunction, new { id, roleId = player.Roleid, ok = false, message });
            return Task.CompletedTask;
        }
    }
}
