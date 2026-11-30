using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal static class BirthdayProgress
{
    internal static void Supply(MissionTable missions, Player player, GachaPayment payment,
        List<int> changedMoney, bool usedTenDrawTicket, int ticketValue, List<KeyValuePair<uint, int>> changed)
    {
        long spent = changedMoney.Any(id => id is MoneyType.FreeDiamond or MoneyType.PayDiamond)
            ? payment.Amount : usedTenDrawTicket ? ticketValue : 0;
        Add(missions, player, 149, spent, changed);
    }

    internal static void Add(MissionTable missions, Player player, int type, long amount,
        List<KeyValuePair<uint, int>> changed, Func<MissionEntry, bool>? matches = null)
    {
        if (amount <= 0) return;
        foreach (var mission in missions.BirthdayReplayMissions)
        {
            if (mission.AchieveType != type || (matches is not null && !matches(mission))) continue;
            int previous = player.GetTask(mission.Group, mission.Id);
            int threshold = mission.RequiredCount(true);
            int progress = MissionFeature.ProgressOf(previous);
            if (threshold is <= 0 or int.MaxValue || progress >= threshold) continue;
            Set(player, mission, previous, (int)Math.Min(threshold, progress + amount), changed);
        }
    }

    internal static void Gift(MissionTable missions, Player player, uint girl, int level, int count,
        List<KeyValuePair<uint, int>> changed)
    {
        Add(missions, player, 18, count, changed);
        Add(missions, player, 68, count, changed, m => m.Counts is [var id, var rarity, _]
            && id == girl && (rarity == 0 || rarity == level));
        Add(missions, player, 236, count, changed, m => m.Counts.Skip(1).Any(id => id == girl));
        foreach (var mission in missions.BirthdayReplayMissions.Where(m => m.AchieveType == 135 &&
                     m.Counts is [_, var id] && id == girl))
        {
            int previous = player.GetTask(mission.Group, mission.Id);
            int progress = MissionFeature.DerivedProgress(player, mission);
            if (progress > MissionFeature.ProgressOf(previous))
                Set(player, mission, previous, progress, changed);
        }
    }

    internal static void RefreshDerived(MissionTable missions, Player player, List<KeyValuePair<uint, int>> changed)
    {
        foreach (var mission in missions.BirthdayReplayMissions)
        {
            int previous = player.GetTask(mission.Group, mission.Id);
            int progress = MissionFeature.DerivedProgress(player, mission);
            if (progress > MissionFeature.ProgressOf(previous))
                Set(player, mission, previous, progress, changed);
        }
    }

    private static void Set(Player player, MissionEntry mission, int previous, int progress, List<KeyValuePair<uint, int>> changed)
    {
        int value = MissionFeature.ComposeTaskValue(progress, MissionFeature.ClaimedOf(previous));
        player.SetTask(mission.Group, mission.Id, value);
        changed.Add(new(Player.ComposeTaskId(mission.Group, mission.Id), value));
    }
}
