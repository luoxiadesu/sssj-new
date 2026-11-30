using System.Text.Json.Nodes;
using SssjServer.Game.Config;
using static SssjServer.Game.Handlers.BirthdayReplayFeature;

namespace SssjServer.Game.Handlers;

internal sealed class TwinBirthdayPass
{
    internal const int Season = 9;
    private const int Group = 66;
    private const int MissionGroup = 18;
    private const int ExperiencePerLevel = 1000;
    private const int ExperiencePerDiamond = 10;
    private const int WeeklyCap = 12000;
    private const int MaxExperience = 100 * ExperiencePerLevel;
    private const string WeekKey = "twinBirthdayPassWeek";
    private static readonly (int Id, int Type, int Count)[] WeeklyMissions =
        [(2261, 29, 20), (2262, 62, 40), (2263, 42, 15), (2264, 23, 20)];

    private readonly MissionTable _missions;
    private readonly Dictionary<(int Level, bool Advanced), int[]> _rewards = new();
    private readonly (long Start, long End)[] _otherSeasons;

    internal TwinBirthdayPass(GameFeatureContext ctx)
    {
        _missions = ctx.Missions;
        string settings = ctx.Options.SettingDirectory;
        var levels = SettingTable.Load(Path.Combine(settings, "battlepass", "levellist.txt"))
            ?? SettingTable.Load(Path.Combine(settings, "BattlePassLevelList.txt"));
        if (levels is not null)
        {
            foreach (var row in levels.Rows)
            {
                int level = levels.Int(row, "Level");
                if (levels.Int(row, "ID") != Season || level is < 1 or > 100) continue;
                int[] normal = LocalPurchaseCatalog.Tuple(levels.Str(row, "NormalAward"));
                int[] advanced = LocalPurchaseCatalog.Tuple(levels.Str(row, "AdvanceAward"));
                if (normal.Length == 5) _rewards[(level, false)] = normal;
                if (advanced.Length == 5) _rewards[(level, true)] = advanced;
            }
        }
        var dates = SettingTable.Load(Path.Combine(settings, "timelist.txt"));
        _otherSeasons = dates is null ? [] : dates.Rows.Where(row => dates.Int(row, "ID") != Season)
            .Select(row => (LocalPurchaseCatalog.Date(dates.Str(row, "StartTime")),
                LocalPurchaseCatalog.Date(dates.Str(row, "EndTime")))).ToArray();
    }

    internal bool IsActive
    {
        get
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return _rewards.Count > 0 && !_otherSeasons.Any(season => now >= season.Start && now < season.End);
        }
    }

    private static int Week => (int)Math.Floor((DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 4 * 3600L - 4 * 86400L) / 604800d);
    internal bool NeedsRefresh(Player player) => IsActive &&
        (player.GetTask(Group, 3) != Season || Read(player.Extra.GetValueOrDefault(WeekKey)) < Week);

    internal void Refresh(Player player, List<KeyValuePair<uint, int>> changes)
    {
        if (!NeedsRefresh(player)) return;
        if (player.GetTask(Group, 3) != Season)
        {
            Set(player, changes, Group, 2, 0);
            Set(player, changes, Group, 3, Season);
            for (int i = 0; i <= 3; i++)
            {
                Set(player, changes, Group, 100 + i, 0);
                Set(player, changes, Group, 200 + i, 0);
            }
        }
        Set(player, changes, Group, 4, 0);
        foreach (var mission in WeeklyMissions) Set(player, changes, MissionGroup, mission.Id, 0);
        player.Extra[WeekKey] = Week;
    }

    internal IEnumerable<int[]> Change(Player player, int command, JsonObject request,
        List<KeyValuePair<uint, int>> changes, List<int> money)
    {
        if (player.Level < 15 && command != 344) throw new InvalidDataException("Pass unlock level not reached");
        Refresh(player, changes);
        switch (command)
        {
            case 341:
                int levels = Read(request["Level"]);
                int experience = player.GetTask(Group, 2);
                if (levels is < 1 or > 100 || experience / ExperiencePerLevel + levels > MaxExperience / ExperiencePerLevel)
                    throw new InvalidDataException("Invalid pass level purchase");
                int gain = levels * ExperiencePerLevel - experience % ExperiencePerLevel;
                if (!ShopFeature.TrySpendMoney(player, MoneyType.FreeDiamond,
                    (gain + ExperiencePerDiamond - 1) / ExperiencePerDiamond, money))
                    throw new InvalidDataException("Insufficient diamonds for pass level");
                AddExperience(player, gain, (id, value) => changes.Add(new(id, value)));
                return [];
            case 342:
                return ClaimLevels(player, request, changes);
            case 343:
                int id = Read(request["nId"]);
                var weekly = WeeklyMissions.FirstOrDefault(row => row.Id == id);
                var mission = _missions.GetAchieveOther(id);
                int flags = player.GetTask(MissionGroup, id);
                if (weekly.Id == 0 || mission is null || MissionFeature.ProgressOf(flags) < weekly.Count ||
                    MissionFeature.ClaimedOf(flags) != 0)
                    throw new InvalidDataException("Pass mission is unavailable");
                int earned = player.GetTask(Group, 4);
                int xp = Math.Max(0, Math.Min(WeeklyCap - earned, mission.Rewards.Sum(row => row[4])));
                Set(player, changes, MissionGroup, id, MissionFeature.ComposeTaskValue(MissionFeature.ProgressOf(flags), 1));
                Set(player, changes, Group, 4, earned + xp);
                AddExperience(player, xp, (key, value) => changes.Add(new(key, value)));
                return [];
            default:
                return [];
        }
    }

    private IEnumerable<int[]> ClaimLevels(Player player, JsonObject request, List<KeyValuePair<uint, int>> changes)
    {
        int reached = player.GetTask(Group, 2) / ExperiencePerLevel;
        foreach (var (key, advanced) in new[] { ("tbBaseLevel", false), ("tbAdvLevel", true) })
        {
            if (request[key] is not JsonArray levels) continue;
            if (advanced && levels.Count > 0 && player.GetTask(Group, 1) != Season)
                throw new InvalidDataException("Advanced pass not owned");
            foreach (int level in levels.Select(Read).Distinct())
            {
                if (level > reached || !_rewards.TryGetValue((level, advanced), out var reward))
                    throw new InvalidDataException("Pass reward is unavailable");
                int task = (advanced ? 200 : 100) + level / 30;
                int flags = player.GetTask(Group, task), bit = 1 << (level % 30);
                if ((flags & bit) != 0) continue;
                Set(player, changes, Group, task, flags | bit);
                yield return reward;
            }
        }
    }

    internal static void Record(Player player, int type, int amount, List<KeyValuePair<uint, int>> changes)
    {
        if (player.GetTask(Group, 3) != Season || amount <= 0) return;
        foreach (var mission in WeeklyMissions.Where(mission => mission.Type == type))
        {
            int value = player.GetTask(MissionGroup, mission.Id);
            int next = (int)Math.Min(mission.Count, (long)MissionFeature.ProgressOf(value) + amount);
            Set(player, changes, MissionGroup, mission.Id,
                MissionFeature.ComposeTaskValue(next, MissionFeature.ClaimedOf(value)));
        }
    }

    internal static void AddExperience(Player player, int gain, Action<uint, int> notify)
    {
        int value = (int)Math.Clamp((long)player.GetTask(Group, 2) + gain, 0, MaxExperience);
        player.SetTask(Group, 2, value);
        notify(Player.ComposeTaskId(Group, 2), value);
    }

    private static int Read(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out int parsed) ? parsed : 0;
}
