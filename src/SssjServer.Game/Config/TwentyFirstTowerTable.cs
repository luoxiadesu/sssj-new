namespace SssjServer.Game.Config;

internal sealed record RestoredTowerLevel(int Id, int Type, int Cost, int MasterExp, int[] Previous,
    List<int[]> First, List<int[]> Fixed, int[] RequiredItem)
{
    internal int Node { get; init; }
    internal int Warzone { get; init; }
    internal bool AnyPrevious { get; init; }
    internal int[] CurrencyCost { get; init; } = [];
    internal int[] ScoreGate { get; init; } = [];
}
internal sealed record RestoredTowerSkill(int Id, int[] Item, int[] Costs);
internal sealed record RestoredTowerGoal(int Id, int Points);
internal sealed record RestoredTowerGoalReward(int Points, List<int[]> Rewards);

internal sealed class TwentyFirstTowerTable
{
    internal Dictionary<int, RestoredTowerLevel> Levels { get; } = new();
    internal Dictionary<(int Zone, int Id), RestoredTowerLevel> VariantLevels { get; } = new();
    internal RestoredTowerLevel? FindLevel(int zone, int id) => VariantLevels.Count > 0
        ? VariantLevels.GetValueOrDefault((zone, id)) : Levels.GetValueOrDefault(id);
    internal Dictionary<int, RestoredTowerSkill> Skills { get; } = new();
    internal Dictionary<int, List<RestoredTowerGoal>> Goals { get; } = new();
    internal Dictionary<int, List<RestoredTowerGoalReward>> GoalRewards { get; } = new();
    internal HashSet<(uint Genre, uint Detail, uint Particular, uint Level)> Tokens { get; } = [];

    internal static TwentyFirstTowerTable Load(string directory, int towerId = 21)
    {
        var result = new TwentyFirstTowerTable();
        string levelFile = towerId switch
        {
            1 => "SmallTowerLevel.txt", 2 => "SwimwearLevel.txt", 3 => "NodeTowerLevel.txt",
            4 => "AnimalizeLevel.txt", 5 => "ChessTowerLevel.txt", 6 => "AbsorbPeakLevel.txt",
            7 => "SeventhTowerLevel.txt", 8 => "EighthLevel.txt", 9 => "NinthTowerLevel.txt",
            10 => "TenthTowerLevel.txt",
            11 => "EleventhTowerLevel.txt",
            12 => "TwelfthTowerLevel.txt",
            13 => "ThirteenthTowerLevel.txt",
            14 => "FourteenthTowerLevel.txt",
            15 => "FifteenthTowerLevel.txt",
            16 => "SixteenthTowerLevel.txt",
            17 => "SeventeenthTowerLevel.txt",
            18 => "EighteenthTowerLevel.txt",
            19 => "NineteenthTowerLevel.txt",
            20 => "TwentiethTowerLevel.txt",
            _ => "TwentyFirstTowerLevel.txt",
        };
        LoadLevels(directory, levelFile, towerId, result);
        var towers = SettingTable.Load(Path.Combine(directory, "Tower.txt"));
        var tower = towers?.Rows.FirstOrDefault(row => towers.Int(row, "Id") == towerId);
        if (towers is not null && tower is not null)
        {
            foreach (string column in new[] { "Money1GDPL", "Money2GDPL" })
                foreach (var item in ChapterTable.ParseTuples(towers.Str(tower, column)))
                    if (item.Length == 4 && item[0] == 15 && item.Skip(1).All(value => value > 0))
                        result.Tokens.Add(((uint)item[0], (uint)item[1], (uint)item[2], (uint)item[3]));
        }
        var skills = towerId < 20 ? null
            : SettingTable.Load(Path.Combine(directory, towerId == 20 ? "TwentiethTowerSkill.txt" : "TowerSkill.txt"));
        if (skills is not null)
            foreach (var row in skills.Rows)
            {
                int id = skills.Int(row, "Id");
                if (id > 0) result.Skills[id] = new(id, Numbers(skills.Str(row, "UpgradeItem")), Numbers(skills.Str(row, "UpgradeCost")));
            }
        var goals = SettingTable.Load(Path.Combine(directory, "TowerGoal.txt"));
        if (goals is not null)
            foreach (var row in goals.Rows)
            {
                if (goals.Int(row, "Id") != towerId) continue;
                int level = goals.Int(row, "LevelId");
                if (!result.Goals.TryGetValue(level, out var list)) result.Goals[level] = list = new();
                list.Add(new(goals.Int(row, "GoalID"), goals.Int(row, "GoalPoint")));
            }
        var awards = SettingTable.Load(Path.Combine(directory, "TowerGoalReward.txt"));
        if (awards is not null)
            foreach (var row in awards.Rows)
            {
                if (awards.Int(row, "Id") != towerId) continue;
                int level = awards.Int(row, "LevelId");
                if (!result.GoalRewards.TryGetValue(level, out var list)) result.GoalRewards[level] = list = new();
                list.Add(new(awards.Int(row, "GoalPoint"), ChapterTable.ParseTuples(awards.Str(row, "Reward"))));
            }
        return result;
    }
    private static void LoadLevels(string directory, string fileName, int towerId,
        TwentyFirstTowerTable result)
    {

        var levels = SettingTable.Load(Path.Combine(directory, fileName));
        if (levels is not null)
            foreach (var row in levels.Rows)
            {
                int id = levels.Int(row, "LevelId");
                bool variants = towerId is 4 or 8;
                if (levels.Int(row, variants ? "ActiveId" : "Id") != towerId || id <= 0) continue;
                var level = new RestoredTowerLevel(id, levels.Int(row, "LevelType"), levels.Int(row, "PreCost"),
                    levels.Int(row, "MasterExp"), Numbers(levels.Str(row, "PreLevelId")),
                    ParseLevelAwards(levels.Str(row, "FirstAward"), towerId),
                    towerId is <= 15 or 20 ? ParseLevelAwards(levels.Str(row, "FixAward"), towerId)
                        : MissionTable.ParseTuples(levels.Str(row, "FixAward")),
                    towerId <= 14 ? [] : Numbers(levels.Str(row, "UnlockCondition")))
                {
                    Node = levels.Int(row, variants ? "Diff" : "NodeId"),
                    Warzone = levels.Int(row, "Warzone"),
                    AnyPrevious = towerId is 2 or 6 or 15 && levels.Int(row, "AllPrePassUnlock") == 0,
                    CurrencyCost = towerId == 12 ? Numbers(levels.Str(row, "OtherCost")) : [],
                    ScoreGate = towerId is 1 or 5 or 9 ? Numbers(levels.Str(row, "UnlockCondition")) : [],
                };
                if (variants) result.VariantLevels[(level.Node, id)] = level;
                else result.Levels[id] = level;
            }
    }

    internal static List<int[]> ParseLevelAwards(string value, int towerId)
    {
        // These tables also group multiple hyphen-delimited rewards inside one bracket pair.
        if (towerId is <= 15 or 20)
            value = System.Text.RegularExpressions.Regex.Replace(value, @"(?<=\d)\s*,\s*(?=\d)", "],[");
        return ChapterTable.ParseTuples(value);
    }

    internal static int[] Numbers(string text) => System.Text.RegularExpressions.Regex.Matches(text, @"\d+")
        .Select(m => int.Parse(m.Value)).ToArray();
}
