using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal sealed class HistoricSwimwear
{
    private const int Group = 34;
    private readonly GameFeatureContext _ctx;
    private readonly int _tower;
    private readonly int _offset;
    private readonly Dictionary<int, (int Required, List<int[]> Items)> _personal;
    private readonly Dictionary<int, (int Required, List<int[]> Items)> _milestones;
    private readonly int _cap;

    internal HistoricSwimwear(GameFeatureContext ctx, int tower)
    {
        _ctx = ctx;
        _tower = tower;
        _offset = tower == 2 ? 0 : 2000;
        string prefix = tower == 2 ? "Swimwear" : "AbsorbPeak";
        _personal = Load(prefix + "ScoreAward");
        _milestones = Load(prefix + "AllServiceScoreAward");
        _cap = _milestones.Values.Select(tier => tier.Required).DefaultIfEmpty(1000).Max();
    }

    private Dictionary<int, (int Required, List<int[]> Items)> Load(string name)
    {
        var result = new Dictionary<int, (int, List<int[]>)>();
        var table = SettingTable.Load(Path.Combine(_ctx.Options.SettingDirectory, name + ".txt"));
        if (table is not null)
            foreach (var row in table.Rows.Where(row => table.Int(row, "Id") == _tower))
                result[table.Int(row, "OrderId")] = (table.Int(row, "Score"), TwentyFirstTowerTable.ParseLevelAwards(table.Str(row, "Awards"), _tower));
        return result;
    }

    private int MilestoneScore(Player player) => Math.Clamp(player.GetTask(Group, _offset + 102), 0, _cap);

    internal JsonObject GetSummary(Player player) => new()
    {
        ["nSwimServerScore"] = MilestoneScore(player),
        ["nAllSwimServerScore"] = _cap,
    };

    internal bool IsProgressReward(int[] item) => item.Length >= 5 && item[0] == 15
        && (_tower == 2 ? item[1] is 17 or 18 or 19 : item[1] is 30 or 31 or 32);

    internal void RecordVictory(Player player, RestoredTowerLevel level, int cardPercent,
        List<KeyValuePair<uint, int>> changes, RewardGrantResult rewards)
    {
        foreach (var item in level.Fixed.Where(IsProgressReward))
        {
            int task = _tower == 2
                ? (item[1] switch { 17 => 102, 18 => 104, _ => 103 })
                : (item[1] switch { 30 => 102, 31 => 104, _ => 103 });
            int count = item[4] + (task == 102 ? item[4] * cardPercent / 100 : 0);
            EarlierTowerMissions.Write(player, changes, Group, _offset + task,
                (int)Math.Min(int.MaxValue, (long)player.GetTask(Group, _offset + task) + count));
            uint detail = (uint)item[1];
            rewards.AddReward(new GrantedReward(15, detail, 1, 1, (uint)count,
                RewardService.FlagFor(RewardSource.FixedAward), 0, 0, _ctx.ItemTemplates.NameOf(15, detail, 1, 1)));
        }
    }

    internal Task Handle(ClientSession session, int cmd, JsonObject request)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        lock (player)
        {
            if (cmd == 61)
                return Reply(session, cmd, new { nTowerId = _tower, Score = MilestoneScore(player) });
            bool personal = cmd == 62;
            var tiers = personal ? _personal : _milestones;
            if (!int.TryParse(request["Index"]?.ToString(), out int index) || !tiers.TryGetValue(index, out var tier))
                return Reply(session, cmd, new { nTowerId = _tower, nError = 2 });
            int task = _offset + (personal ? 200 : 150) + index;
            int score = personal ? player.GetTask(Group, _offset + 102) : MilestoneScore(player);
            if (score < tier.Required || player.GetTask(Group, task) > 0)
                return Reply(session, cmd, new { nTowerId = _tower, nError = score < tier.Required ? 8 : 13 });
            using var mutation = new ActivityMutation(player);
            var reward = _ctx.Rewards.Grant(player, tier.Items, RewardSource.Extra);
            var changes = new List<KeyValuePair<uint, int>>();
            EarlierTowerMissions.Write(player, changes, Group, task, 1);
            try { _ctx.Store.SaveRequired(player); mutation.Commit(); }
            catch (Exception ex)
            {
                Log.Warn($"[tower{_tower}] Failed to save point claim: {ex.Message}");
                return Reply(session, cmd, new { nTowerId = _tower, nError = 2 });
            }
            GameNotify.PushRewards(session, player, reward);
            GameNotify.PushTaskValues(session, changes);
            return Reply(session, cmd, new { nTowerId = _tower, tbAward = reward.ToAwardTuples() });
        }
    }

    private Task Reply(ClientSession session, int cmd, object data)
    {
        _ctx.LuaCalls.CallClient(session, cmd, data);
        return Task.CompletedTask;
    }
}
