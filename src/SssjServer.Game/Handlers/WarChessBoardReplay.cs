using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal sealed class WarChessBoardReplay(GameFeatureContext ctx, WarChessReplayTable table)
{
    private const int Group = 97;
    private const int MapTask = 201;
    private const int StepsTask = 202;
    private const int EncounterTask = 203;
    private const int RoundTask = 207;
    private const int GridBase = 500;
    private const int LocalStepsPerTeam = 2;

    internal void Install() => ctx.MapLuaCall(539, Handle);

    private static int Read(JsonObject request, string key) =>
        request[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;

    private Task Handle(ClientSession session, int cmd, JsonNode? param)
    {
        if (session.Tag is not Player player || param is not JsonObject request) return Task.CompletedTask;
        int type = Read(request, "nType");
        lock (player)
        {
            if (type == 8)
            {
                int requestedSeason = Read(request, "id");
                var info = new JsonObject();
                foreach (var key in table.Maps.Keys.Where(key => key.Season == requestedSeason))
                {
                    int rounds = player.GetTask(Group, RoundKey(key.Season, key.Map, key.Difficulty));
                    if (rounds > 0) info[$"{key.Map}_{key.Difficulty}"] = rounds;
                }
                return Reply(session, cmd, new { nType = type, tbInfo = info });
            }
            int active = player.GetTask(Group, MapTask);
            int season = active & 1023, mapId = (active >> 10) & 1023, difficulty = active >> 20;
            if (type is 2 or 3 or 4 or 5 or 7 && player.GetTask(Group, EncounterTask) != 0)
                return Error(session, cmd, type, 4);
            var changes = new Dictionary<uint, int>();
            Item? consumed = null;
            using var mutation = new ActivityMutation(player);
            switch (type)
            {
                case 1:
                    season = Read(request, "id");
                    mapId = Read(request, "mapId");
                    difficulty = Read(request, "diff");
                    if (active != 0) return Error(session, cmd, type, 2);
                    if (!table.Maps.TryGetValue((season, mapId, difficulty), out var start)
                        || player.GetTask(Group, 113 + season * 1000) == 0
                        || difficulty > 1 && (player.GetTask(Group, PassKey(season, mapId)) & (1 << (difficulty - 1))) == 0)
                        return Error(session, cmd, type, 1);
                    int first = Read(request, "team1"), second = Read(request, "team2");
                    var births = start.Players.Select(pos => Grid(pos, start)).ToHashSet();
                    if (first == second || !births.Contains(first) || !births.Contains(second))
                        return Error(session, cmd, type, 3);

                    Set(MapTask, season | (mapId << 10) | (difficulty << 20));
                    Set(StepsTask, LocalStepsPerTeam | (LocalStepsPerTeam << 16));
                    Set(RoundTask, 1);
                    Set(204, 100 | (100 << 8) | (100 << 16));
                    Set(205, 100 | (100 << 8) | (100 << 16));
                    Set(GridBase + Grid(start.Cafe, start), 1);
                    foreach (var pos in start.Blocked) Set(GridBase + Grid(pos, start), 11);
                    for (int i = 0; i < start.Bosses.Count; i++)
                    {
                        Set(GridBase + Grid(start.Bosses[i], start), 6 + i);
                        Set(301 + i, 10000);
                    }
                    Set(GridBase + first, 3);
                    Set(GridBase + second, 4);
                    break;

                case 2:
                    if (active == 0) return Reply(session, cmd, new { nType = type });
                    for (int key = 201; key <= 209; key++) Set(key, 0);
                    for (int key = 301; key <= 305; key++) Set(key, 0);
                    if (table.Maps.TryGetValue((season, mapId, difficulty), out var old))
                        for (int grid = 1; grid <= CellCount(old); grid++) Set(GridBase + grid, 0);
                    break;

                case 3:
                    if (!table.Maps.TryGetValue((season, mapId, difficulty), out var map)
                        || player.GetTask(Group, 206) != 0)
                        return Error(session, cmd, type, 4);
                    int team = Read(request, "teamId"), destination = Read(request, "gridId");
                    if (team is not (1 or 2) || destination < 1 || destination > CellCount(map))
                        return Error(session, cmd, type, 4);
                    int source = Enumerable.Range(1, CellCount(map))
                        .FirstOrDefault(grid => player.GetTask(Group, GridBase + grid) == team + 2);
                    int width = map.Size[0] + 1;
                    int shift = (team - 1) * 16, steps = player.GetTask(Group, StepsTask);
                    if (source == 0 || ((steps >> shift) & 65535) == 0
                        || Math.Abs((source - 1) % width - (destination - 1) % width)
                            + Math.Abs((source - 1) / width - (destination - 1) / width) != 1)
                        return Error(session, cmd, type, 4);
                    int occupant = player.GetTask(Group, GridBase + destination);
                    if (occupant >= 6 && occupant <= 5 + map.Bosses.Count)
                    {
                        Set(EncounterTask, (team << 1) | ((occupant - 5) << 6));
                        Set(StepsTask, steps - (1 << shift));
                        break;
                    }
                    if (occupant != 0) return Error(session, cmd, type, 4);
                    Set(GridBase + source, 0);
                    Set(GridBase + destination, team + 2);
                    Set(StepsTask, steps - (1 << shift));
                    break;

                case 4:
                    if (active == 0 || player.GetTask(Group, 206) != 0)
                        return Error(session, cmd, type, 4);
                    Set(206, 1 << 29);
                    break;

                case 5:
                    int phase = player.GetTask(Group, 206);
                    if (!table.Maps.TryGetValue((season, mapId, difficulty), out var bossMap)
                        || (phase >> 29) != 1)
                        return Error(session, cmd, type, 4);
                    if (request["tbMove"] is JsonObject move)
                    {
                        int boss = Read(move, "bossIdx"), from = Read(move, "fromGrid"), to = Read(move, "aimGrid");
                        int cells = CellCount(bossMap);
                        if (boss < 1 || boss > bossMap.Bosses.Count || from < 1 || from > cells || to < 1 || to > cells
                            || ((phase | player.GetTask(Group, 208)) & (1 << boss)) != 0 || player.GetTask(Group, GridBase + from) != 5 + boss
                            || !Adjacent(from, to, bossMap))
                            return Error(session, cmd, type, 4);
                        int target = player.GetTask(Group, GridBase + to);
                        if (target == 1)
                        {
                            Set(206, 3 << 29);
                            break;
                        }
                        if (target is 3 or 4)
                        {
                            Set(EncounterTask, 1 | ((target - 2) << 1) | (boss << 6));
                            Set(206, phase | (1 << boss));
                            break;
                        }
                        if (target != 0) return Error(session, cmd, type, 4);
                        Set(GridBase + from, 0);
                        Set(GridBase + to, 5 + boss);
                        Set(206, phase | (1 << boss));
                        break;
                    }
                    if (request["tbMove"] is not null) return Error(session, cmd, type, 4);
                    Set(206, 0);
                    Set(208, 0);
                    int previousRound = player.GetTask(Group, RoundTask);
                    Set(RoundTask, (previousRound & ~65535) | Math.Min(65535, (previousRound & 65535) + 1));
                    Set(StepsTask, LocalStepsPerTeam | (LocalStepsPerTeam << 16));
                    break;

                case 7:
                    if (!table.Maps.TryGetValue((season, mapId, difficulty), out var itemMap)
                        || player.GetTask(Group, 206) != 0
                        || !table.Items.TryGetValue((season, Read(request, "itemId")), out var rule)
                        || rule.Item.Length != 4)
                        return Error(session, cmd, type, 4);
                    int round = player.GetTask(Group, RoundTask), used = (int)((uint)round >> 16);
                    int cell = Read(request, "gridId");
                    if (cell < 1 || cell > CellCount(itemMap) || used == 65535
                        || itemMap.ItemLimit >= 0 && used >= itemMap.ItemLimit)
                        return Error(session, cmd, type, 4);
                    consumed = player.Items.FirstOrDefault(item => item.Count > 0 && item.Genre == rule.Item[0]
                        && item.Detail == rule.Item[1] && item.Particular == rule.Item[2] && item.Level == rule.Item[3]);
                    if (consumed is null) return Error(session, cmd, type, 4);
                    int state = player.GetTask(Group, GridBase + cell);
                    if (rule.Skill is 1 or 2)
                    {
                        int targetTeam = Read(request, "teamIdx");
                        if (targetTeam is not (1 or 2) || state != targetTeam + 2)
                            return Error(session, cmd, type, 4);
                        int offset = (targetTeam - 1) * 16, packedSteps = player.GetTask(Group, StepsTask);
                        int nextSteps = Math.Min(65535, ((packedSteps >> offset) & 65535) + rule.Skill);
                        Set(StepsTask, (packedSteps & ~(65535 << offset)) | (nextSteps << offset));
                    }
                    else if (rule.Skill == 3 && state == 0 && KeepsCafeReachable(player, itemMap, cell))
                    {
                        Set(GridBase + cell, 12);
                    }
                    else if (rule.Skill == 4)
                    {
                        int targetBoss = Read(request, "bossIdx");
                        int freeze = player.GetTask(Group, 208);
                        if (targetBoss < 1 || targetBoss > itemMap.Bosses.Count || state != 5 + targetBoss
                            || (freeze & (1 << targetBoss)) != 0
                            || table.Bosses[itemMap.Bosses[targetBoss - 1][2]].Skill == 3)
                            return Error(session, cmd, type, 4);
                        Set(208, freeze | (1 << targetBoss));
                    }
                    else return Error(session, cmd, type, 4);
                    if (--consumed.Count == 0) player.Items.Remove(consumed);
                    Set(RoundTask, ((used + 1) << 16) | (round & 65535));
                    break;

                default:
                    return Error(session, cmd, type, 4);
            }

            try { ctx.Store.SaveRequired(player); }
            catch (IOException) { return Error(session, cmd, type, 2); }
            mutation.Commit();
            GameNotify.PushTaskValues(session, changes.ToArray());
            if (consumed is { Count: 0 }) GameNotify.PushItemsRemoved(session, new[] { consumed });
            else if (consumed is not null) GameNotify.PushItems(session, new[] { consumed });
            return Reply(session, cmd, new { nType = type });

            void Set(int key, int value)
            {
                if (player.GetTask(Group, key) == value) return;
                player.SetTask(Group, key, value);
                changes[Player.ComposeTaskId(Group, key)] = value;
            }
        }
    }

    internal static int PassKey(int season, int map) => 210 + season * 1000 + map;
    internal static int RoundKey(int season, int map, int difficulty) => 250 + season * 1000 + map + (difficulty - 1) * 20;

    private static bool KeepsCafeReachable(Player player, WarChessMap map, int blocked)
    {
        int cafe = Grid(map.Cafe, map), count = CellCount(map);
        var visited = new HashSet<int> { cafe };
        var frontier = new Queue<int>();
        frontier.Enqueue(cafe);
        while (frontier.TryDequeue(out int source))
            for (int cell = 1; cell <= count; cell++)
            {
                int state = player.GetTask(Group, GridBase + cell);
                if (cell != blocked && state is not (11 or 12) && Adjacent(source, cell, map) && visited.Add(cell))
                    frontier.Enqueue(cell);
            }
        return Enumerable.Range(1, count).All(cell =>
            player.GetTask(Group, GridBase + cell) is not (>= 6 and <= 10) || visited.Contains(cell));
    }

    private static bool Adjacent(int first, int second, WarChessMap map)
    {
        int width = map.Size[0] + 1;
        return Math.Abs((first - 1) % width - (second - 1) % width)
            + Math.Abs((first - 1) / width - (second - 1) / width) == 1;
    }

    private static int Grid(int[] point, WarChessMap map) => 1 + point[0] + point[1] * (map.Size[0] + 1);
    private static int CellCount(WarChessMap map) => (map.Size[0] + 1) * (map.Size[1] + 1);
    private Task Error(ClientSession session, int cmd, int type, int error) =>
        Reply(session, cmd, new { nType = type, nError = error });

    private Task Reply(ClientSession session, int cmd, object payload)
    {
        ctx.LuaCalls.CallClient(session, cmd, payload);
        return Task.CompletedTask;
    }
}
