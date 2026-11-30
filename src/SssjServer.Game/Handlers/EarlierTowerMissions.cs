using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal static class EarlierTowerMissions
{
    private sealed record Rules(int Activity, int Daily, int Last, int Group, int GoalBase, int[] SpStages);
    private static readonly Dictionary<int, Rules> ByTower = new()
    {
        [1] = new(27, 141, 222, 9, 10000, [5, 10, 15, 20, 25]),
        [2] = new(31, 401, 423, 34, 0, []),
        [3] = new(33, 451, 490, 9, 30000, [18, 19, 20, 21]),
        [4] = new(35, 501, 546, 34, 0, []),
        [5] = new(39, 651, 682, 9, 20000, [18, 19, 20, 21]),
        [6] = new(49, 1001, 1016, 34, 20000, [17, 18, 19, 20, 21]),
        [7] = new(44, 60860, 60884, 9, 50000, [18, 19, 20, 21]),
        [8] = new(68, 1150, 1210, 34, 0, []),
        [9] = new(73, 1380, 1395, 160, 60000, [18, 19, 20, 21]),
        [10] = new(80, 1440, 1455, 64, 10000, [1, 6, 11, 16, 21]),
        [11] = new(118, 860, 884, 64, 20000, [18, 19, 20, 21]),
        [12] = new(137, 2600, 2615, 64, 30000, [18, 19, 20, 21]),
        [13] = new(157, 1880, 1895, 9, 60000, [18, 19, 20, 21]),
        [14] = new(181, 1960, 1975, 96, 10000, [18, 19, 20, 21]),
        [15] = new(194, 2920, 2936, 64, 50000, [17, 18, 19, 20, 21]),
    };
    private static readonly Dictionary<int, int> TokenTowers = new()
    {
        [7] = 1, [15] = 3, [29] = 5, [33] = 7, [42] = 9,
        [46] = 10, [71] = 11, [76] = 12, [90] = 13, [101] = 14, [104] = 15,
    };

    internal static int TowerForActivity(int activity) =>
        ByTower.FirstOrDefault(pair => pair.Value.Activity == activity).Key;

    internal static int DailyId(int tower) => ByTower[tower].Daily;
    private static IEnumerable<int> MissionIds(Rules rules) => rules.Activity switch
    {
        27 => Enumerable.Range(161, 6).Concat(Enumerable.Range(191, 7)).Concat([221, 222]),
        33 => Enumerable.Range(461, 7).Concat(Enumerable.Range(471, 5)).Concat(Enumerable.Range(480, 11)),
        35 => [511, 512, 516, 517, 518, 521, 526, 527, 528, 529, 531, 532, 533, 534, 535, 541, 542, 543, 544, 545, 546],
        39 => Enumerable.Range(661, 6).Concat(Enumerable.Range(671, 7)).Concat([681, 682]),
        68 => [1151, 1152, 1160, 1161, 1162, 1170, 1180, 1181, 1182, 1183, 1190, 1191, 1192, 1193, 1194, 1200, 1201, 1202, 1203, 1204, 1210],
        _ => Enumerable.Range(rules.Daily + 1, rules.Last - rules.Daily),
    };

    private static int RewardDetail(int tower, MissionEntry entry) => tower == 7 && entry.Counts[2] == 71 ? 33 : entry.Counts[2];

    internal static void Sync(Player player, GameFeatureContext ctx, int tower,
        List<KeyValuePair<uint, int>> changes)
    {
        var rules = ByTower[tower];
        long spScore = rules.SpStages.Sum(stage => (long)Math.Max(0, player.GetTask(rules.Group, rules.GoalBase + stage)));
        foreach (int id in MissionIds(rules))
        {
            var entry = ctx.Missions.GetAchieveOther(id);
            if (entry is null) continue;
            long progress = entry.Type switch
            {
                99 => spScore,
                101 when tower == 1 => player.GetTask(9, 1100 + entry.Counts.ElementAtOrDefault(1)) > 0 ? 1 : 0,
                108 when tower is 2 or 3 or 4 or 6 or 7 or 8 or 11 => player.GetTask(rules.Group, tower switch
                    { 2 => 102, 3 => 3004, 4 => 1008, 6 => 2102, 7 => 3504, 8 => 3008, _ => 7004 }),
                111 when tower is 3 or 7 or 11 => player.GetTask(rules.Group, tower switch { 3 => 3490, 7 => 3990, _ => 7490 }),
                112 or 113 or 114 or 115 or 138 when tower is 4 or 8 => HistoricRoguelike.MissionProgress(player, tower, entry),
                181 when tower == 12 => rules.SpStages.Sum(stage => (long)Math.Max(0, player.GetTask(64, 8201 + stage))),
                45 when entry.Counts.Count >= 5 && entry.Counts[1] == 15 &&
                    ctx.ItemTemplates.TryGetMoneyId(15, (uint)RewardDetail(tower, entry), 1, 1, out int money) => player.GetMoney(money),
                45 when entry.Counts.Count >= 5 => player.Items.Where(i => i.Genre == entry.Counts[1] &&
                    i.Detail == entry.Counts[2] && i.Particular == entry.Counts[3] && i.Level == entry.Counts[4])
                    .Sum(i => (long)i.Count),
                _ => 0,
            };
            Tower21Missions.SetProgress(player, entry, progress, changes);
        }
    }

    internal static void TokensGained(Player player, MissionTable missions, uint detail, int count, RewardGrantResult result)
    {
        if (count <= 0 || !TokenTowers.TryGetValue((int)detail, out int tower)) return;
        var rules = ByTower[tower];
        var changes = new List<KeyValuePair<uint, int>>();
        foreach (int id in MissionIds(rules))
        {
            var entry = missions.GetAchieveOther(id);
            if (entry is not { Type: 45 } || entry.Counts.Count < 5 || entry.Counts[1] != 15 || RewardDetail(tower, entry) != detail)
                continue;
            int current = MissionFeature.ProgressOf(player.GetTask(18, id));
            Tower21Missions.SetProgress(player, entry, (long)current + count, changes);
        }
        foreach (var change in changes) result.NoteTask(change.Key, change.Value);
    }

    internal static bool IsTalentReward(int tower, int[] item) => item.Length >= 5 && item[0] == 15 &&
        ((tower == 10 && item[1] == 47) || (tower == 15 && item[1] is 105 or 106));

    internal static void Talent(Player player, GameFeatureContext ctx, int tower, RestoredTowerLevel level,
        List<KeyValuePair<uint, int>> changes, RewardGrantResult rewards)
    {
        foreach (var item in level.Fixed)
        {
            if (!IsTalentReward(tower, item) || item[4] <= 0) continue;
            int task = (tower, item[1]) switch
            {
                (10, 47) when level.Warzone is >= 2 and <= 5 => 2090 + level.Warzone - 1,
                (15, 106) => 3692,
                (15, 105) => 3693,
                _ => 0,
            };
            if (task > 0)
            {
                Write(player, changes, 64, task, (int)Math.Min(int.MaxValue, (long)player.GetTask(64, task) + item[4]));
                uint detail = (uint)item[1];
                rewards.AddReward(new GrantedReward(15, detail, 1, 1, (uint)item[4],
                    RewardService.FlagFor(RewardSource.FixedAward), 0, 0, ctx.ItemTemplates.NameOf(15, detail, 1, 1)));
            }
        }
    }

    internal static void Write(Player player, List<KeyValuePair<uint, int>> changes, int group, int key, int value)
    {
        if (player.GetTask(group, key) == value) return;
        player.SetTask(group, key, value);
        changes.Add(new(Player.ComposeTaskId(group, key), value));
    }
}
