using System.Numerics;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal sealed class ChapterStarAwards
{
    private const int TaskGroup = 14;
    private const int ClaimedMask = 0xff;
    private readonly Dictionary<(int Chapter, int Difficulty, int Position), Box> _boxes = new();
    internal sealed record Box(int Stars, List<int[]> Items);

    internal ChapterStarAwards(string? settingDirectory)
    {
        if (settingDirectory is null) return;
        var table = SettingTable.Load(Path.Combine(settingDirectory, "StarAward.txt"))
            ?? SettingTable.Load(Path.Combine(settingDirectory, "Map", "StarAward.txt"));
        if (table is null) return;
        foreach (var row in table.Rows)
        {
            int chapter = table.Int(row, "Chapter");
            int difficulty = table.Int(row, "Difficult");
            int position = table.Int(row, "Pos");
            int stars = table.Int(row, "Stars");
            if (chapter is < 1 or > 255 || difficulty is < 1 or > 2 || position is < 1 or > 3 || stars <= 0)
                continue;
            var items = new List<int[]>();
            for (int column = 1; column <= 5; column++)
                items.AddRange(ChapterTable.ParseTuples(table.Str(row, $"Item{column}"))
                    .Where(item => item.Length == 5 && item[0] > 0 && item[4] > 0));
            if (items.Count > 0) _boxes[(chapter, difficulty, position)] = new Box(stars, items);
        }
    }

    internal Box? Find(int chapter, int difficulty, int position)
        => _boxes.GetValueOrDefault((chapter, difficulty, position));

    internal static int TaskId(int chapter, int difficulty) => (chapter << 8) | difficulty;
    internal static uint TaskKey(int chapter, int difficulty) => Player.ComposeTaskId(TaskGroup, TaskId(chapter, difficulty));
    internal static int Read(Player player, int chapter, int difficulty) => player.GetTask(TaskGroup, TaskId(chapter, difficulty));
    internal static void Write(Player player, int chapter, int difficulty, int value)
        => player.SetTask(TaskGroup, TaskId(chapter, difficulty), value);

    internal static void Restore(ChapterTable chapters, Player player)
    {
        lock (player)
        {
            foreach (var group in chapters.All.Where(HasStars).GroupBy(level => (level.Chapter, level.Diff)))
                Refresh(player, group.Key.Chapter, group.Key.Diff, group);
        }
    }

    internal static KeyValuePair<uint, int>? Refresh(ChapterTable chapters, Player player, int chapter, int difficulty)
    {
        if (difficulty is < 1 or > 2) return null;
        return Refresh(player, chapter, difficulty, chapters.All.Where(level =>
            level.Chapter == chapter && level.Diff == difficulty && HasStars(level)));
    }

    private static bool HasStars(ChapterLevel level)
        => level.Chapter is >= 1 and <= 255 && level.Diff is 1 or 2 && level.StarType > 0;

    private static KeyValuePair<uint, int>? Refresh(Player player, int chapter, int difficulty,
        IEnumerable<ChapterLevel> levels)
    {
        int previous = Read(player, chapter, difficulty);
        int stars = levels.Sum(level =>
        {
            int progress = player.GetLevelStar(level.MapId);
            return MapList.PassCount(progress) > 0 ? BitOperations.PopCount((uint)MapList.Stars(progress)) : 0;
        });
        int value = (stars << 8) | (previous & ClaimedMask);
        if (value == previous) return null;
        Write(player, chapter, difficulty, value);
        return new(TaskKey(chapter, difficulty), value);
    }
}
