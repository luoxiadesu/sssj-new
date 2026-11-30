using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal static class CardSynchronization
{
    internal static List<Item> ApplyVictory(Player player, CardTable cards, MissionTable missions,
        IReadOnlyList<BattleMainCard> lineup, int spentVigour, List<KeyValuePair<uint, int>> taskChanges)
    {
        var changed = new List<Item>();
        if (spentVigour <= 0) return changed;

        foreach (var participant in lineup.DistinctBy(card => card.Guid))
        {
            if (participant.Genre != CardFeature.CardGenre) continue;
            var row = cards.RefitOf((int)participant.Genre, (int)participant.Girl,
                (int)participant.Particular, (int)participant.Rarity);
            if (row is null || row.VigourToSync <= 0 || row.MaxRefit == 0) continue;

            var item = player.GetItem(participant.Guid);
            if (item is null || item.Count == 0 || item.Genre != participant.Genre ||
                item.Detail != participant.Girl || item.Particular != participant.Particular ||
                item.Level != participant.Rarity) continue;

            int cap = row.Steps.Max(step => step.NeedSync);
            if (item.SyncRate >= cap) continue;
            item.SyncRate = (uint)Math.Min(cap, item.SyncRate + (long)spentVigour * row.VigourToSync);
            changed.Add(item);
        }

        if (changed.Count > 0)
        {
            foreach (var entry in missions.AchieveOther.Values.Where(entry => entry.AchieveType is 193 or 230))
                RaiseProgress(player, entry, MissionFeature.DerivedProgress(player, entry), taskChanges);
        }
        return changed;
    }

    internal static void RecordRefit(Player player, MissionTable missions, List<KeyValuePair<uint, int>> taskChanges)
    {
        foreach (var entry in missions.Achieve.Values.Concat(missions.AchieveOther.Values)
                     .Where(entry => entry.AchieveType == 171))
        {
            int progress = MissionFeature.ProgressOf(player.GetTask(entry.Group, entry.Id));
            RaiseProgress(player, entry, progress + 1, taskChanges);
        }
    }

    private static void RaiseProgress(Player player, MissionEntry entry, int progress,
        List<KeyValuePair<uint, int>> taskChanges)
    {
        int old = player.GetTask(entry.Group, entry.Id);
        if (progress <= MissionFeature.ProgressOf(old)) return;
        int next = MissionFeature.ComposeTaskValue(progress, MissionFeature.ClaimedOf(old));
        if (next == old) return;
        player.SetTask(entry.Group, entry.Id, next);
        taskChanges.Add(new(Player.ComposeTaskId(entry.Group, entry.Id), next));
    }
}
