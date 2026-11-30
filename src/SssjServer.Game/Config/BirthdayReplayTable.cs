namespace SssjServer.Game.Config;

internal sealed class BirthdayReplayTable
{
    internal const int Qianji2020ActivityId = 116;
    internal const int QianjiGirlId = 6;
    internal sealed record Blessing(int Girl, int Score, int Currency, List<int[]> Awards);
    internal sealed record Cake(int[] Item, int Type, int[] Blessing, int Draws, int[] Materials, int BuyCost);
    internal sealed record Prize(int[] Award, int Weight, int Stock);
    internal Dictionary<int, Dictionary<int, ActivityHubTable.Matrix>> Parties { get; } = new();
    internal Dictionary<int, Blessing> Blessings { get; } = new();
    internal Dictionary<int, Cake> Cakes { get; } = new();
    internal Dictionary<(int Pool, bool Unlimited), List<Prize>> Pools { get; } = new();
    internal int[] DailyMissions { get; private set; } = [];
    internal int DailyMissionCount { get; private set; }
    internal int[] PuzzleMissions { get; private set; } = [];
    internal int PuzzleCurrency { get; private set; }
    internal int PuzzlePieces { get; private set; }
    internal List<int[]> PuzzleAwards { get; private set; } = [];
    internal int[] OtherMissions { get; private set; } = [];
    internal int[] GirlPools { get; private set; } = [];
    internal int Currency { get; private set; }
    internal int MaxBlessing { get; private set; }
    internal bool HasTwins => Cakes.Count > 0 && Blessings.Count > 0 && GirlPools.Length == 2 && Currency > 0 && MaxBlessing > 0;

    internal static BirthdayReplayTable Load(string directory, MissionTable missions)
    {
        var result = new BirthdayReplayTable();
        SettingTable? Read(string name) => SettingTable.Load(Path.Combine(directory, name + ".txt"));
        var birthdays = Read("SodukuActivityBirth");
        var matrix = Read("SodukuActivity");
        if (birthdays is not null && matrix is not null)
        {
            var ui = birthdays.Rows.ToDictionary(row => birthdays.Int(row, "Id"),
                row => birthdays.Str(row, "BirthUIName"));
            var valid = matrix.Rows.GroupBy(row => matrix.Int(row, "Id"))
                .Where(group => ui.GetValueOrDefault(group.Key) == "UI_BirthSudokuSP" ||
                    (group.Key == Qianji2020ActivityId && ui.GetValueOrDefault(group.Key) == "UI_BirthSudokuBoxType"))
                .OrderBy(group => group.Key);
            var latest = new Dictionary<int, (int Id, Dictionary<int, ActivityHubTable.Matrix> Grid)>();
            foreach (var rows in valid)
            {
                bool qianji2020 = rows.Key == Qianji2020ActivityId;
                int missionCount = qianji2020 ? 7 : 9;
                int slotCount = qianji2020 ? 7 : 6;
                int missionsPerSlot = qianji2020 ? 1 : 3;
                var grid = rows.Select(row => new ActivityHubTable.Matrix(matrix.Int(row, "Index"),
                    PartsRefitTable.ParseDashInts(matrix.Str(row, "AchievementList")),
                    ActivityHubTable.Awards(matrix.Str(row, "Reward"))))
                    .ToDictionary(row => row.Index);
                if (!grid.TryGetValue(0, out var final) || final.Awards.Count != 1 ||
                    final.Awards[0] is not [1, >= 1 and <= 16, 22, 4, 1] ||
                    final.Missions.Count != missionCount || final.Missions.Distinct().Count() != missionCount ||
                    final.Missions.Any(id => missions.GetAchieveOther(id) is null) ||
                    Enumerable.Range(1, slotCount).Any(index => !grid.TryGetValue(index, out var prize) ||
                        prize.Awards.Count == 0 || prize.Missions.Count != missionsPerSlot ||
                        prize.Missions.Any(id => !final.Missions.Contains(id)))) continue;
                if (qianji2020)
                {
                    if (grid.Count == slotCount + 1 && final.Awards[0][1] == QianjiGirlId &&
                        Enumerable.Range(1, slotCount).Select(index => grid[index].Missions[0]).Distinct().Count() == missionCount)
                        result.Parties.Add(rows.Key, grid);
                    continue;
                }
                latest[final.Awards[0][1]] = (rows.Key, grid);
            }
            foreach (var party in latest.Values) result.Parties.Add(party.Id, party.Grid);
        }

        var twin = Read("GeminiBirthday");
        var config = twin?.Rows.FirstOrDefault(row => twin.Int(row, "Id") == 1);
        if (twin is null || config is null) return result;
        result.Currency = twin.Int(config, "CurrencyType");
        result.MaxBlessing = twin.Int(config, "BlessMax");
        result.GirlPools = [twin.Int(config, "RewardPoolId1"), twin.Int(config, "RewardPoolId2")];
        result.DailyMissions = Ids(twin.Str(config, "DailyMission"))
            .Where(id => missions.GetAchieveOther(id) is not null).Distinct().ToArray();
        result.DailyMissionCount = Math.Clamp(twin.Int(config, "DailyMissionCount"), 0, result.DailyMissions.Length);
        result.OtherMissions = Ids(twin.Str(config, "NormalMission"))
            .Concat(Ids(twin.Str(config, "SpMission"))).ToArray();
        var puzzle = Read("DailyPuzzleCfg");
        var puzzleRow = puzzle?.Rows.FirstOrDefault(row => puzzle.Int(row, "VER") == 5 && puzzle.Int(row, "ID") == 1);
        var puzzleMissions = Read("DailyPuzzleMissionCfg");
        var puzzleMissionRow = puzzleMissions?.Rows.FirstOrDefault(row => puzzleMissions.Int(row, "VER") == 5);
        if (puzzle is not null && puzzleRow is not null && puzzleMissions is not null && puzzleMissionRow is not null)
        {
            result.PuzzleCurrency = puzzle.Int(puzzleRow, "MONEY");
            result.PuzzlePieces = puzzle.Int(puzzleRow, "COUNT");
            result.PuzzleAwards = ActivityHubTable.Awards(puzzle.Str(puzzleRow, "AWARD"));
            result.PuzzleMissions = Ids(puzzleMissions.Str(puzzleMissionRow, "TASKPOOL"))
                .Where(id => missions.GetAchieveOther(id) is not null).Distinct().ToArray();
        }

        var blessings = Read("BlessingMission");
        if (blessings is not null)
            foreach (var row in blessings.Rows.Where(row => blessings.Int(row, "ActId") == 1))
                result.Blessings.Add(blessings.Int(row, "MissionId"), new(blessings.Int(row, "Girl"),
                    blessings.Int(row, "BlessValue"), blessings.Int(row, "CurrencyCount"),
                    ActivityHubTable.Awards(blessings.Str(row, "Rewards"))));
        var gifts = Read("GiftItem");
        if (gifts is not null)
            foreach (var row in gifts.Rows.Where(row => gifts.Int(row, "ActId") == 1))
            {
                int Value(string key) => gifts.Int(row, key);
                var item = Ids(gifts.Str(row, "GDPL"), '-').ToArray();
                if (item.Length != 4) continue;
                result.Cakes.Add(Value("Idx"), new(item, Value("Type"), [Value("BlessVal1"), Value("BlessVal2")],
                    Value("LimitCount"), [Value("Stuff1Id"), Value("Stuff1Num"), Value("Stuff2Id"), Value("Stuff2Num")],
                    Value("BuyCost")));
            }
        var pools = Read("RewardsPool");
        if (pools is not null)
            foreach (var row in pools.Rows.Where(row => result.GirlPools.Contains(pools.Int(row, "Id"))))
            {
                int id = pools.Int(row, "Id"), weight = pools.Int(row, "Weight"), stock = pools.Int(row, "Count");
                bool unlimited = pools.Int(row, "Limitless") == 1;
                var awards = ActivityHubTable.Awards(pools.Str(row, "OtherItem"));
                if (awards.Count != 1 || weight <= 0 || stock <= 0) continue;
                if (!result.Pools.TryGetValue((id, unlimited), out var prizes))
                    result.Pools[(id, unlimited)] = prizes = new();
                prizes.Add(new(awards[0], weight, stock));
            }
        return result;
    }

    private static IEnumerable<int> Ids(string text, char separator = ',') =>
        text.Trim('[', ']').Split(separator).Select(value => int.TryParse(value, out int id) ? id : 0)
            .Where(id => id > 0);
}
