namespace SssjServer.Game.Config;

internal sealed record WarChessSeason(int Shop, int Activity, int[] Currencies);
internal sealed record WarChessStage(int Type, int Map, int Cost, int[] Previous, List<int[]> First, List<int[]> Fixed);
internal sealed record WarChessMap(int ItemLimit, int[] Size, List<int[]> Players, List<int[]> Bosses,
    List<int[]> Blocked, int[] Cafe);
internal sealed record WarChessBoss(int Season, int Stage, int Skill);

internal sealed class WarChessReplayTable
{
    internal Dictionary<int, WarChessSeason> Seasons { get; } = new();
    internal Dictionary<(int Season, int Stage), WarChessStage> Stages { get; } = new();
    internal Dictionary<(int Season, int Map, int Difficulty), WarChessMap> Maps { get; } = new();
    internal Dictionary<(int Season, int Id), (int[] Item, int Skill)> Items { get; } = new();
    internal Dictionary<int, WarChessBoss> Bosses { get; } = new();

    internal static WarChessReplayTable Load(string directory)
    {
        var result = new WarChessReplayTable();
        var seasons = SettingTable.Load(Path.Combine(directory, "WarChessTower.txt"));
        if (seasons is not null)
            foreach (var row in seasons.Rows.Where(row => seasons.Int(row, "Id") > 0))
                result.Seasons.Add(seasons.Int(row, "Id"), new(seasons.Int(row, "ShopId"),
                    seasons.Int(row, "NormalActivityId"), Numbers(seasons.Str(row, "MoneyType"))));

        var stages = SettingTable.Load(Path.Combine(directory, "WarChessTowerLevel.txt"));
        if (stages is not null)
            foreach (var row in stages.Rows.Where(row => stages.Int(row, "Id") > 0))
                result.Stages.Add((stages.Int(row, "Id"), stages.Int(row, "LevelId")),
                    new(stages.Int(row, "LevelType"), stages.Int(row, "MapId"), stages.Int(row, "PreCost"),
                    Numbers(stages.Str(row, "PreLevelId")), Tuples(stages.Str(row, "FirstAward")),
                    Tuples(stages.Str(row, "FixAward"))));

        var maps = SettingTable.Load(Path.Combine(directory, "ChessMap.txt"));
        if (maps is not null)
            foreach (var row in maps.Rows.Where(row => maps.Int(row, "Id") > 0))
                result.Maps.Add((maps.Int(row, "Id"), maps.Int(row, "MapId"), maps.Int(row, "Diff")),
                    new(maps.Int(row, "MaxItemCount"), Numbers(maps.Str(row, "MapSize")),
                    Tuples(maps.Str(row, "PlayerBirthPos")), Tuples(maps.Str(row, "BossBirthPos")),
                    Tuples(maps.Str(row, "UnmovablePos")), Numbers(maps.Str(row, "CafePos"))));

        var bosses = SettingTable.Load(Path.Combine(directory, "ChessBoss.txt"));
        if (bosses is not null)
            foreach (var row in bosses.Rows.Where(row => bosses.Int(row, "Id") > 0))
                result.Bosses.Add(bosses.Int(row, "Id"), new(bosses.Int(row, "ActId"),
                    bosses.Int(row, "LevelId"), bosses.Int(row, "SpSkillId")));
        var items = SettingTable.Load(Path.Combine(directory, "SpItem.txt"));
        if (items is not null)
            foreach (var row in items.Rows.Where(row => items.Int(row, "Id") > 0))
                result.Items.Add((items.Int(row, "Id"), items.Int(row, "ItemId")),
                    (Numbers(items.Str(row, "GDPL")), items.Int(row, "SpSkill")));
        return result;
    }

    private static int[] Numbers(string value) => TwentyFirstTowerTable.Numbers(value);

    private static List<int[]> Tuples(string value) => value.Split(',', StringSplitOptions.RemoveEmptyEntries)
        .Select(Numbers).Where(tuple => tuple.Length > 0).ToList();
}
