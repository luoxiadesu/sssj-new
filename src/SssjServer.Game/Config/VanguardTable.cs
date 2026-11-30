using System.Text.RegularExpressions;

namespace SssjServer.Game.Config;

internal sealed class VanguardTable
{
    internal const int Episode = 2;
    internal record Object(int Wave, int Id, int X, int Y);
    internal record Board(int Diff, int Cost, int Width, int Height, Object Boss, int[] Waves,
        Object[] Enemies, int[] EnemyPool, Object[] Blocks, int[] PickupWaves, Object[] Pickups, Object[] Teams);
    internal record Encounter(int Id, int Cost, int Energy, int Exp, int Draws, int[][][] First,
        int[][] Fixed, int[][] Random);
    internal Dictionary<int, Board> Boards { get; } = new();
    internal Dictionary<int, Encounter> Encounters { get; } = new();
    internal int[] MissionIds { get; private set; } = [];
    internal int[][] Chest { get; private set; } = [];

    internal static VanguardTable Load(string directory)
    {
        SettingTable Read(string name) => SettingTable.Load(Path.Combine(directory, name + ".txt"))
            ?? throw new InvalidDataException($"Vanguard: missing {name}");
        var result = new VanguardTable();
        var calendar = Read("OpenTime");
        var entry = calendar.Rows.Single(row => calendar.Int(row, "Id") == Episode);
        result.MissionIds = Numbers(calendar.Str(entry, "MissionList"));
        var remakes = Read("Remake");
        var objects = Read("LevelObjCfg");
        foreach (var row in objects.Rows.Where(row => objects.Int(row, "ActId") == Episode))
        {
            string Field(string name) => objects.Str(row, name);
            int diff = objects.Int(row, "Diff");
            var remake = remakes.Rows.Single(r => remakes.Int(r, "Id") == Episode && remakes.Int(r, "Diff") == diff);
            var board = new Board(diff, remakes.Int(remake, "PreCost"), remakes.Int(remake, "GridCountX"),
                remakes.Int(remake, "GridCountY"), Objects(Field("BossCfg")).Single(),
                Numbers(Field("NpcNum")), Objects(Field("NpcCfg")), Numbers(Field("NpcPool")),
                Objects(Field("BlockCfg")), Numbers(Field("BuffNum")), Objects(Field("BuffCfg")), Objects(Field("PlayerCfg")));
            if (board.Width != 8 || board.Height != 8 || board.Teams.Length != 2 || board.Waves.Length == 0 ||
                board.Waves.Length != board.PickupWaves.Length || board.EnemyPool.Length == 0)
                throw new InvalidDataException($"Vanguard: unsupported board {diff}");
            result.Boards.Add(diff, board);
        }
        var ids = result.Boards.Values.SelectMany(board => board.EnemyPool.Concat(board.Enemies.Select(e => e.Id))
            .Append(board.Boss.Id)).ToHashSet();
        var levels = Read("Levels");
        foreach (var row in levels.Rows.Where(row => ids.Contains(levels.Int(row, "Id"))))
        {
            int Id(string field) => levels.Int(row, field);
            string Field(string field) => levels.Str(row, field);
            var level = new Encounter(Id("Id"), Id("Vigour"), Id("Enery"), Id("MasterExp"), Id("RandDropNum"),
                Pools(Field("FirstAward")), ChapterTable.ParseTuples(Field("FixAward")).ToArray(),
                ChapterTable.ParseTuples(Field("RandomAward")).ToArray());
            result.Encounters.Add(level.Id, level);
        }
        var items = Read("ItemPrefabPath");
        var chest = items.Rows.Single(row => items.Int(row, "Id") == 894);
        result.Chest = WeightedRows(items.Str(chest, "Paras"));
        if (result.Boards.Count != 3 || result.Encounters.Count != ids.Count ||
            result.MissionIds.Length != 14 || result.Chest.Length == 0)
            throw new InvalidDataException("Vanguard: incomplete episode configuration");
        return result;
    }

    private static int[] Numbers(string field) => Regex.Matches(field, "[0-9]+")
        .Select(match => int.Parse(match.Value)).ToArray();
    private static Object[] Objects(string field) => Regex.Matches(field, @"[0-9]+(?:-[0-9]+){2,3}")
        .Select(m => Numbers(m.Value)).Select(n => n.Length == 4
            ? new Object(n[0], n[1], n[2], n[3]) : new Object(0, n[0], n[1], n[2])).ToArray();
    private static int[][] WeightedRows(string field) => Regex.Matches(field, @"\{([0-9]+,){5}[0-9]+\}")
        .Select(m => Numbers(m.Value)).ToArray();
    private static int[][][] Pools(string field) => Regex.Matches(field,
        @"\{\{(?:[0-9]+,){5}[0-9]+\}(?:,\{(?:[0-9]+,){5}[0-9]+\})*\}")
        .Select(m => WeightedRows(m.Value)).ToArray();
}
