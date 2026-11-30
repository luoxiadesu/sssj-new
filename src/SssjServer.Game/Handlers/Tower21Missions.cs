using System.Text.Json.Nodes;
using SssjServer.Game.Config;
namespace SssjServer.Game.Handlers;

internal static class Tower21Missions
{
    internal const string DayKey = "tower21MissionDay";
    private static readonly int[] Tower17SpStages = [7, 13, 19, 22];
    private static int DailyId(int towerId) => towerId switch
    {
        >= 1 and <= 15 => EarlierTowerMissions.DailyId(towerId),
        16 => 3110, 17 => 3150, 18 => 3170, 19 => 4300, 20 => 5300, 22 => 5800, 23 => 5851, _ => 5600,
    };
    internal static bool RefreshDaily(Player player, long now, List<KeyValuePair<uint, int>> changes, int towerId = 21)
    {
        string dayKey = towerId == 21 ? DayKey : $"tower{towerId}MissionDay";
        int dailyId = DailyId(towerId);
        long day = GachaFreeDraws.Day(now);
        bool known = long.TryParse(player.Extra.GetValueOrDefault(dayKey)?.ToString(), out long previous);
        if (known && previous >= day) return false;
        // An old save without a day marker keeps its existing earned/claimed state.
        if (known && player.GetTask(18, dailyId) != 0)
        {
            player.SetTask(18, dailyId, 0);
            changes.Add(new(Player.ComposeTaskId(18, dailyId), 0));
        }
        player.Extra[dayKey] = JsonValue.Create(day);
        return true;
    }
    internal static void ActPassed(Player player, MissionTable missions, long now, List<KeyValuePair<uint, int>> changes, int towerId = 21)
    {
        RefreshDaily(player, now, changes, towerId);
        int dailyId = DailyId(towerId);
        long progress = towerId is >= 1 and <= 15 or 17 or 18 or 19
            ? MissionFeature.ProgressOf(player.GetTask(18, dailyId)) + 1L : 1;
        SetProgress(player, missions.GetAchieveOther(dailyId), progress, changes);
    }
    internal static void SyncSp(Player player, MissionTable missions, List<KeyValuePair<uint, int>> changes, int towerId = 21)
    {
        var (offset, firstStage, stageCount, first, last) = towerId switch
        {
            17 => (20000, 0, 0, 3151, 3157),
            18 => (30000, 13, 4, 3171, 3177),
            19 => (40000, 18, 4, 4301, 4307),
            20 => (50000, 18, 3, 5301, 5305),
            _ => (60000, 18, 5, 5601, 5607),
        };
        var stageIds = towerId == 17 ? Tower17SpStages : Enumerable.Range(firstStage, stageCount);
        long total = stageIds.Sum(id => (long)Math.Max(0, player.GetTask(96, offset + id)));
        for (int id = first; id <= last; id++)
            SetProgress(player, missions.GetAchieveOther(id), total, changes);
    }
    internal static void TokensGained(Player player, MissionTable missions, int count, RewardGrantResult result, int towerId = 21)
    {
        if (count <= 0) return;
        var changes = new List<KeyValuePair<uint, int>>();
        var (first, countOfGoals) = towerId switch
        {
            17 => (3158, 6), 18 => (3178, 6), 19 => (4308, 6), 20 => (5306, 5), 22 => (5808, 7), 23 => (5859, 7), _ => (5608, 7),
        };
        for (int id = first; id < first + countOfGoals; id++)
        {
            var entry = missions.GetAchieveOther(id);
            if (entry is null) continue;
            long total = (long)MissionFeature.ProgressOf(player.GetTask(18, id)) + count;
            SetProgress(player, entry, total, changes);
        }
        foreach (var change in changes) result.NoteTask(change.Key, change.Value);
    }
    internal static void SyncTower20Card(Player player, MissionTable missions, List<KeyValuePair<uint, int>> changes)
    {
        if (player.Items.Any(item => item.Genre == 1 && item.Detail == 12 && item.Particular == 30
            && item.Level == 3 && item.Count > 0))
            SetProgress(player, missions.GetAchieveOther(5311), 1, changes);
    }

    internal static void SyncTower19Card(Player player, MissionTable missions, List<KeyValuePair<uint, int>> changes)
    {
        if (player.Items.Any(item => item.Genre == 1 && item.Detail == 6 && item.Particular == 6
            && item.Level == 3 && item.Count > 0))
            SetProgress(player, missions.GetAchieveOther(4314), 1, changes);
    }

    internal static void SyncTower18Items(Player player, MissionTable missions, List<KeyValuePair<uint, int>> changes)
    {
        if (player.Items.Any(item => item.Genre == 2 && item.Detail == 5 && item.Particular == 23
            && item.Level == 1 && item.Count > 0))
            SetProgress(player, missions.GetAchieveOther(3184), 1, changes);
        if (player.Items.Any(item => item.Genre == 1 && item.Detail == 1 && item.Particular == 29
            && item.Level == 3 && item.Count > 0))
            SetProgress(player, missions.GetAchieveOther(3185), 1, changes);
    }

    internal static void SyncTower17Items(Player player, MissionTable missions, List<KeyValuePair<uint, int>> changes)
    {
        if (player.Items.Any(item => item.Genre == 2 && item.Detail == 2 && item.Particular == 25
            && item.Level == 1 && item.Count > 0))
            SetProgress(player, missions.GetAchieveOther(3164), 1, changes);
        if (player.Items.Any(item => item.Genre == 1 && item.Detail == 14 && item.Particular == 21
            && item.Level == 3 && item.Count > 0))
            SetProgress(player, missions.GetAchieveOther(3165), 1, changes);
    }

    internal static void SyncWarChessScore(Player player, MissionTable missions, List<KeyValuePair<uint, int>> changes, int season)
    {
        long total = Enumerable.Range(1, 5).Sum(map => (long)Math.Max(0, player.GetTask(97, 320 + season * 1000 + map)));
        int first = season == 1 ? 5801 : 5852;
        for (int id = first; id < first + 7; id++)
            SetProgress(player, missions.GetAchieveOther(id), total, changes);
    }

    internal static void SetProgress(Player player, MissionEntry? entry, long progress, List<KeyValuePair<uint, int>> changes)
    {
        if (entry is null) return;
        int old = player.GetTask(18, entry.Id);
        int value = MissionFeature.ComposeTaskValue((int)Math.Max(MissionFeature.ProgressOf(old),
            Math.Min(progress, entry.RequiredCount(true))), MissionFeature.ClaimedOf(old));
        if (old == value) return;
        player.SetTask(18, entry.Id, value);
        changes.Add(new(Player.ComposeTaskId(18, entry.Id), value));
    }
}

public sealed class Tower21MissionFeature : IGameFeature, IGamePulseFeature
{
    private GameFeatureContext _ctx = null!;
    public string Name => "第16至23期活动任务日切与积分进度";
    public void Install(GameFeatureContext ctx)
    {
        _ctx = ctx;
        ctx.OnPlayerPrepare((session, player) => Refresh(session, player, false));
    }
    public void OnPlayerPulse(SssjServer.Core.ClientSession session, Player player) => Refresh(session, player, true);
    private void Refresh(SssjServer.Core.ClientSession session, Player player, bool push)
    {
        lock (player)
        {
            var changes = new List<KeyValuePair<uint, int>>();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            bool dayChanged = Tower21Missions.RefreshDaily(player, now, changes);
            for (int tower = 1; tower <= 15; tower++)
            {
                dayChanged |= Tower21Missions.RefreshDaily(player, now, changes, tower);
                EarlierTowerMissions.Sync(player, _ctx, tower, changes);
            }
            dayChanged |= Tower21Missions.RefreshDaily(player, now, changes, 16);
            Tower21Missions.SyncSp(player, _ctx.Missions, changes);
            dayChanged |= Tower21Missions.RefreshDaily(player, now, changes, 17);
            Tower21Missions.SyncSp(player, _ctx.Missions, changes, 17);
            Tower21Missions.SyncTower17Items(player, _ctx.Missions, changes);
            dayChanged |= Tower21Missions.RefreshDaily(player, now, changes, 18);
            Tower21Missions.SyncSp(player, _ctx.Missions, changes, 18);
            Tower21Missions.SyncTower18Items(player, _ctx.Missions, changes);
            dayChanged |= Tower21Missions.RefreshDaily(player, now, changes, 19);
            Tower21Missions.SyncSp(player, _ctx.Missions, changes, 19);
            Tower21Missions.SyncTower19Card(player, _ctx.Missions, changes);
            dayChanged |= Tower21Missions.RefreshDaily(player, now, changes, 20);
            Tower21Missions.SyncSp(player, _ctx.Missions, changes, 20);
            Tower21Missions.SyncTower20Card(player, _ctx.Missions, changes);
            dayChanged |= Tower21Missions.RefreshDaily(player, now, changes, 22);
            dayChanged |= Tower21Missions.RefreshDaily(player, now, changes, 23);
            Tower21Missions.SyncWarChessScore(player, _ctx.Missions, changes, 1);
            Tower21Missions.SyncWarChessScore(player, _ctx.Missions, changes, 2);
            if (dayChanged || changes.Count > 0) _ctx.Store.Save(player);
            if (push && changes.Count > 0) GameNotify.PushTaskValues(session, changes);
        }
    }
}
