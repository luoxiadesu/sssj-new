using System.Text.Json;
using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

public sealed class VanguardFeature : IGameFeature
{
    private const int Info = 360, Stage = 361, Move = 362, Quit = 364, Select = 365, Claim = 366;
    internal const int FightEndCmd = 363;
    internal const string SaveKey = "offlineVanguard";
    private const int HealthScale = 10000, MaxEnergy = 6;
    private const int BeginnerLevelLimit = 35, BeginnerVigourPercent = 50;
    private GameFeatureContext _ctx = null!;
    private VanguardTable _table = null!;
    private uint _unlockMap;
    public string Name => "手机版暗影尖兵（第一期常驻）";

    private sealed record Tile(int Id, int Type, int X, int Y);
    private sealed record Preview(int Team, Tile Target);
    private sealed record Battle(string Token, Preview Selection, int Spent);
    private sealed class Team
    {
        public int X { get; set; }
        public int Y { get; set; }
        public uint[] Cards { get; set; } = new uint[3];
        public int[] Health { get; set; } = new int[3];
        public int Shield { get; set; } = HealthScale;
        public int Energy { get; set; } = MaxEnergy;
        public int Buff { get; set; }
    }
    private sealed class Run
    {
        public int Diff { get; set; }
        public int Wave { get; set; }
        public int MinorClears { get; set; }
        public bool BossSpawned { get; set; }
        public bool BossCleared { get; set; }
        public Team[] Teams { get; set; } = [];
        public List<Tile> Tiles { get; set; } = [];
        public List<long[]> Loot { get; set; } = [];
        public Preview? Next { get; set; }
        public Battle? Attempt { get; set; }
    }
    private sealed class State
    {
        public int MaxDiff { get; set; } = 1;
        public int Week { get; set; } = -1;
        public Run? Active { get; set; }
        public HashSet<int> FirstClears { get; set; } = [];
        public string? LastToken { get; set; }
        public JsonObject? LastResult { get; set; }
    }

    public void Install(GameFeatureContext ctx)
    {
        if (ctx.Options.ServerName != "手机单机") return;
        var directory = Path.GetFullPath(ctx.Options.SettingDirectory);
        _table = VanguardTable.Load(directory);
        _unlockMap = SystemUnlockTable.Load(directory).Get("UI_UnlockRemake")?.MapId
            ?? throw new InvalidDataException("Vanguard: missing unlock rule");
        _ctx = ctx;
        foreach (int cmd in new[] { Info, Stage, Move, FightEndCmd, Quit, Select, Claim })
            ctx.MapLuaCall(cmd, Handle);
        ctx.OnPlayerPrepare((_, player) =>
        {
            lock (player)
            {
                if (!Unlocked(player) || player.Extra.GetValueOrDefault(SaveKey) is not { } existing) return;
                var state = existing.Deserialize<State>();
                if (state is null) return;
                using var mutation = new ActivityMutation(player);
                if (RefreshWeek(player, state, []) && Save(player, state)) mutation.Commit();
            }
        });
    }

    private bool Unlocked(Player player) => player.GetLevelStar(_unlockMap) > 0;

    private Task Handle(ClientSession session, int cmd, JsonNode? param)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        lock (player)
        {
            var request = param as JsonObject;
            var state = player.Extra.GetValueOrDefault(SaveKey)?.Deserialize<State>() ?? new State();
            if (!Unlocked(player))
                return Error(session, cmd, 2, request);

            using var mutation = new ActivityMutation(player);
            var tasks = new List<KeyValuePair<uint, int>>();
            bool dirty = RefreshWeek(player, state, tasks);
            var rewards = new RewardGrantResult();
            var run = state.Active;
            int previousVigour = player.Vigour;
            bool won = false;
            JsonObject reply;
            switch (cmd)
            {
                case Info:
                    reply = new JsonObject { ["tbAct"] = Act(state, player) };
                    break;
                case Select:
                {
                    int diff = Int(request, "nDiff");
                    if (run is not null)
                    {
                        if (diff != run.Diff) return Error(session, cmd, 2, request);
                        if (ReadRoster(player) is not { } roster) return Error(session, cmd, 7, request);
                        RefreshRoster(run, roster);
                        Refund(player, run);
                        run.Next = null;
                    }
                    else
                    {
                        if (!_table.Boards.TryGetValue(diff, out var board) || diff > state.MaxDiff)
                            return Error(session, cmd, 2, request);
                        var cards = ReadRoster(player);
                        if (cards is null) return Error(session, cmd, 7, request);
                        int cost = VigourCost(player, board.Cost);
                        if (!player.TrySpendVigour(cost)) return VigourError(session, cmd, player, request, cost);
                        run = state.Active = new Run { Diff = diff };
                        run.Teams = board.Teams.Select((t, i) => new Team
                        {
                            X = t.X, Y = t.Y, Cards = cards[i],
                            Health = cards[i].Select(c => c == 0 ? 0 : HealthScale).ToArray()
                        }).ToArray();
                        run.Tiles.AddRange(board.Blocks.Select(b => new Tile(b.Id, 5, b.X, b.Y)));
                        NextWave(run, board);
                        state.LastResult = null;
                        state.LastToken = null;
                    }
                    dirty = true;
                    reply = Board(state, player);
                    break;
                }
                case Move:
                {
                    if (run is null || run.Attempt is not null || !SameRoster(player, run))
                        return Error(session, cmd, 2, request);
                    int teamId = Int(request, "nTeamId");
                    if (teamId is < 1 or > 2 || request?["tbPos"] is not JsonArray { Count: 2 } pos)
                        return Error(session, cmd, 2, request);
                    int x = Int(pos[0]), y = Int(pos[1]);
                    var board = _table.Boards[run.Diff];
                    var team = run.Teams[teamId - 1];
                    if (x == team.X && y == team.Y || !Reachable(run, board, teamId, x, y))
                        return Error(session, cmd, 2, request);
                    var tile = run.Tiles.FirstOrDefault(t => t.X == x && t.Y == y);
                    int[][]? box = null;
                    if (tile is { Type: 2 or 3 })
                        run.Next = new Preview(teamId, tile);
                    else
                    {
                        run.Next = null;
                        (team.X, team.Y) = (x, y);
                        if (tile is not null)
                        {
                            run.Tiles.Remove(tile);
                            switch (tile.Id)
                            {
                                case 893:
                                    for (int i = 0; i < 3; i++)
                                        if (team.Cards[i] != 0) team.Health[i] = Math.Min(HealthScale, team.Health[i] + 5000);
                                    break;
                                case 894:
                                    _ctx.Rewards.Grant(player, Draw(_table.Chest), RewardSource.Extra, rewards);
                                    AppendLoot(run, rewards);
                                    box = rewards.ToAwardTuples();
                                    break;
                                case 895: team.Energy = Math.Min(MaxEnergy, team.Energy + 2); break;
                                case 896: team.Buff = 615; break;
                                case 897: team.Shield = Math.Min(HealthScale, team.Shield + 5000); break;
                            }
                        }
                    }
                    dirty = true;
                    reply = Board(state, player);
                    if (box is not null) reply["tbBox"] = JsonSerializer.SerializeToNode(box);
                    reply["picked"] = tile?.Type == 4 ? tile.Id : 0;
                    reply["nTeamId"] = teamId;
                    break;
                }
                case Stage:
                {
                    if (run is null) return Error(session, cmd, 2, request);
                    string? action = request?["action"]?.ToString();
                    if (action == "cancel")
                    {
                        if (run.Attempt is null || run.Attempt.Token != request?["battleToken"]?.ToString())
                            return Error(session, cmd, 2, request);
                        Refund(player, run);
                        run.Next = null;
                        dirty = true;
                        reply = Board(state, player);
                        reply["action"] = "cancel";
                        break;
                    }
                    if (action != "begin" || !SameRoster(player, run) || run.Next is not { } next ||
                        next.Team != Int(request, "nTeamId") || next.Target.Id != Int(request, "nLevelId"))
                        return Error(session, cmd, 2, request);
                    var team = run.Teams[next.Team - 1];
                    if (!team.Health.Any(hp => hp > 0)) return Error(session, cmd, 2, request);
                    var encounter = _table.Encounters[next.Target.Id];
                    if (run.Attempt is null)
                    {
                        int cost = VigourCost(player, encounter.Cost);
                        if (!player.TrySpendVigour(cost)) return VigourError(session, cmd, player, request, cost);
                        run.Attempt = new Battle(Guid.NewGuid().ToString("N"), next, cost);
                        dirty = true;
                    }
                    reply = new JsonObject { ["action"] = "begin", ["battleToken"] = run.Attempt.Token,
                        ["nTeamId"] = next.Team, ["nLevelId"] = encounter.Id };
                    break;
                }
                case FightEndCmd:
                {
                    var token = request?["battleToken"]?.ToString();
                    if (token is not null && state.LastToken == token && state.LastResult is not null)
                    {
                        Send(session, cmd, state.LastResult);
                        return Task.CompletedTask;
                    }
                    int ret = Int(request, "nRet", -1);
                    if (run?.Attempt is not { } battle || token != battle.Token || ret is < 0 or > 1 ||
                        Int(request, "nTeamId") != battle.Selection.Team ||
                        Int(request, "nLevelId") != battle.Selection.Target.Id ||
                        request?["health"] is not JsonArray { Count: 3 } hp || !SameRoster(player, run))
                        return Error(session, cmd, 2, request);
                    var team = run.Teams[battle.Selection.Team - 1];
                    for (int i = 0; i < 3; i++)
                        team.Health[i] = team.Cards[i] == 0 ? 0 : Math.Clamp(Int(hp[i]), 0, HealthScale);
                    team.Shield = Math.Clamp(Int(request, "shield"), 0, HealthScale);
                    var tile = battle.Selection.Target;
                    var encounter = _table.Encounters[tile.Id];
                    team.Energy = Math.Max(0, team.Energy - encounter.Energy);
                    team.Buff = 0;
                    run.Attempt = null;
                    run.Next = null;
                    won = ret == 1;
                    if (won)
                    {
                        (team.X, team.Y) = (tile.X, tile.Y);
                        run.Tiles.Remove(tile);
                        if (state.FirstClears.Add(tile.Id))
                            foreach (var pool in encounter.First)
                                _ctx.Rewards.Grant(player, Draw(pool), RewardSource.FirstAward, rewards);
                        _ctx.Rewards.Grant(player, encounter.Fixed, RewardSource.FixedAward, rewards);
                        _ctx.Rewards.Grant(player, _ctx.Rewards.DrawRandom(encounter.Random, encounter.Draws), RewardSource.RandomAward, rewards);
                        AppendLoot(run, rewards);
                        PlayerProgress.AddMasterExp(player, _ctx.PlayerExp, encounter.Exp);
                        AdvanceTasks(player, tile.Type == 2 ? 169 : 168, tasks);
                        var board = _table.Boards[run.Diff];
                        if (tile.Type == 2)
                        {
                            run.BossCleared = true;
                            state.MaxDiff = Math.Max(state.MaxDiff, Math.Min(run.Diff + 1, _table.Boards.Count));
                        }
                        else
                        {
                            run.MinorClears++;
                            foreach (var block in board.Blocks.Where(b => b.Wave > 0 && b.Wave <= run.MinorClears))
                                run.Tiles.RemoveAll(t => t.Type == 5 && t.X == block.X && t.Y == block.Y);
                            if (!run.Tiles.Any(t => t.Type == 3) && run.Wave < board.Waves.Length) NextWave(run, board);
                            TrySpawnBoss(run, board);
                        }
                    }
                    reply = Board(state, player);
                    reply["battleToken"] = token;
                    if (won)
                    {
                        reply["tbAward"] = JsonSerializer.SerializeToNode(rewards.ToAwardTuples());
                        reply["nMasterExp"] = encounter.Exp;
                        reply["nCardExp"] = 0;
                    }
                    state.LastToken = token;
                    state.LastResult = (JsonObject)reply.DeepClone();
                    dirty = true;
                    break;
                }
                case Quit:
                    if (run?.Attempt is not null) Refund(player, run);
                    state.Active = null;
                    state.LastToken = null;
                    state.LastResult = null;
                    dirty = true;
                    reply = new JsonObject { ["tbAct"] = Act(state, player) };
                    break;
                case Claim:
                {
                    int id = Int(request, "nId");
                    var entry = _table.MissionIds.Contains(id) ? _ctx.Missions.GetAchieveOther(id) : null;
                    int bits = player.GetTask(18, id);
                    if (entry is null || MissionFeature.ClaimedOf(bits) != 0 ||
                        MissionFeature.ProgressOf(bits) < entry.RequiredCount(true) ||
                        entry.PreId > 0 && MissionFeature.ClaimedOf(player.GetTask(18, entry.PreId)) == 0)
                    {
                        if (dirty && Save(player, state)) { mutation.Commit(); GameNotify.PushTaskValues(session, tasks); }
                        return Error(session, cmd, 2, request);
                    }
                    SetTask(player, id, MissionFeature.ComposeTaskValue(MissionFeature.ProgressOf(bits), 1), tasks);
                    _ctx.Rewards.Grant(player, entry.Rewards, RewardSource.Extra, rewards);
                    reply = new JsonObject { ["Reward"] = JsonSerializer.SerializeToNode(rewards.ToAwardTuples()) };
                    dirty = true;
                    break;
                }
                default: return Task.CompletedTask;
            }
            if (dirty && !Save(player, state)) return Error(session, cmd, 8, request);
            mutation.Commit();
            if (previousVigour != player.Vigour) GameNotify.PushMoney(session, player, MoneyType.Vigour);
            GameNotify.PushRewards(session, player, rewards);
            GameNotify.PushTaskValues(session, tasks);
            if (won) GameNotify.PushLevelExp(session, player);
            Send(session, cmd, reply);
            return Task.CompletedTask;
        }
    }

    private bool Save(Player player, State state)
    {
        try
        {
            player.Extra[SaveKey] = JsonSerializer.SerializeToNode(state);
            _ctx.Store.SaveRequired(player);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"[vanguard] Save failed: {ex.Message}");
            return false;
        }
    }
    private int VigourPercent(Player player)
    {
        if (!_ctx.Options.SpendVigour) return 0;
        return player.Level < BeginnerLevelLimit ? BeginnerVigourPercent : 100;
    }

    private int VigourCost(Player player, int baseCost) => (int)(((long)baseCost * VigourPercent(player) + 99) / 100);

    private Task VigourError(ClientSession session, int cmd, Player player, JsonObject? request, int cost)
    {
        GameNotify.PushMoney(session, player, MoneyType.Vigour);
        Send(session, cmd, new JsonObject
        {
            ["nErr"] = 5,
            ["action"] = request?["action"]?.DeepClone(),
            ["nVigour"] = player.Vigour,
            ["nRequiredVigour"] = cost,
            ["nVigourPercent"] = VigourPercent(player)
        });
        return Task.CompletedTask;
    }

    private static void Refund(Player player, Run run)
    {
        if (run.Attempt is { Spent: > 0 } a) player.SetMoney(MoneyType.Vigour, player.Vigour + a.Spent);
        run.Attempt = null;
    }
    private uint[][]? ReadRoster(Player player)
    {
        var cards = new uint[2][];
        var used = new HashSet<uint>();
        for (int i = 0; i < cards.Length; i++)
        {
            uint id = (uint)(4201 + i);
            if (CoopLobbyRoster.Build(_ctx, player, id) is null) return null;
            var formation = player.Formations.Single(f => f.Id == id);
            cards[i] = formation.Slots.Select(s => s.MainCardGuid).Concat(new uint[3]).Take(3).ToArray();
            // The board avatar always uses the first slot. Match the native board's one swap.
            if (cards[i][0] == 0)
            {
                int first = Array.FindIndex(cards[i], guid => guid != 0);
                (cards[i][0], cards[i][first]) = (cards[i][first], cards[i][0]);
            }
            foreach (var guid in formation.Slots.SelectMany(s => s.SecondaryCardGuids.Concat(s.RuneItems)
                         .Append(s.MainCardGuid).Append(s.WeaponGuid)).Where(g => g != 0))
                if (!used.Add(guid)) return null;
        }
        return cards;
    }
    private bool SameRoster(Player player, Run run) => ReadRoster(player) is { } cards &&
        run.Teams.Select((team, i) => team.Cards.SequenceEqual(cards[i])).All(same => same);
    private static void RefreshRoster(Run run, uint[][] roster)
    {
        for (int i = 0; i < roster.Length; i++)
        {
            var team = run.Teams[i];
            if (team.Cards.SequenceEqual(roster[i])) continue;
            int replacementHealth = team.Health.Where((_, slot) => team.Cards[slot] != 0).Min();
            var newHealth = roster[i].Select(guid =>
            {
                int oldSlot = Array.IndexOf(team.Cards, guid);
                return guid == 0 ? 0 : oldSlot < 0 ? replacementHealth : team.Health[oldSlot];
            }).ToArray();
            team.Cards = roster[i];
            team.Health = newHealth;
        }
    }

    private static bool Occupied(Run run, int x, int y) => run.Teams.Any(t => t.X == x && t.Y == y) ||
        run.Tiles.Any(t => t.X == x && t.Y == y);
    private static bool Reachable(Run run, VanguardTable.Board board, int teamId, int x, int y)
    {
        bool Inside(int a, int b) => a > 0 && b > 0 && a <= board.Width && b <= board.Height;
        if (!Inside(x, y) || run.Tiles.Any(t => t.X == x && t.Y == y && t.Type == 5)) return false;
        var other = run.Teams[2 - teamId];
        if (other.X == x && other.Y == y) return false;
        var team = run.Teams[teamId - 1];
        var queue = new Queue<(int X, int Y)>();
        var seen = new HashSet<(int X, int Y)> { (team.X, team.Y) };
        queue.Enqueue((team.X, team.Y));
        while (queue.TryDequeue(out var p))
        {
            foreach (var cell in new[] { (p.X - 1, p.Y), (p.X + 1, p.Y), (p.X, p.Y - 1), (p.X, p.Y + 1) })
            {
                if (!Inside(cell.Item1, cell.Item2)) continue;
                if (cell == (x, y)) return true;
                if (seen.Add(cell) && !Occupied(run, cell.Item1, cell.Item2)) queue.Enqueue(cell);
            }
        }
        return false;
    }
    private static bool Place(Run run, VanguardTable.Board board, int id, int type, int x, int y)
    {
        if (!Occupied(run, x, y) && (Reachable(run, board, 1, x, y) || Reachable(run, board, 2, x, y)))
        {
            run.Tiles.Add(new Tile(id, type, x, y));
            return true;
        }
        return false;
    }
    private static void PlaceNear(Run run, VanguardTable.Board board, int id, int type, int x, int y)
    {
        if (Place(run, board, id, type, x, y)) return;
        var cells = from a in Enumerable.Range(1, board.Width) from b in Enumerable.Range(1, board.Height)
            where (a, b) != (board.Boss.X, board.Boss.Y) &&
                  !board.Pickups.Concat(board.Enemies).Any(o => o.Wave > run.Wave && o.X == a && o.Y == b)
            orderby Math.Abs(a - x) + Math.Abs(b - y), a, b select (a, b);
        foreach (var (a, b) in cells) if (Place(run, board, id, type, a, b)) return;
        throw new InvalidOperationException("Vanguard board has no available tile");
    }
    private static void NextWave(Run run, VanguardTable.Board board)
    {
        run.Wave++;
        foreach (var tile in board.Pickups.Where(o => o.Wave == run.Wave))
            PlaceNear(run, board, tile.Id, 4, tile.X, tile.Y);
        int count = 0;
        foreach (var tile in board.Enemies.Where(o => o.Wave == run.Wave))
        {
            PlaceNear(run, board, tile.Id, 3, tile.X, tile.Y);
            count++;
        }
        for (; count < board.Waves[run.Wave - 1]; count++)
            PlaceNear(run, board, board.EnemyPool[Random.Shared.Next(board.EnemyPool.Length)], 3, count == 0 ? 3 : 7, 4);
    }
    private static void TrySpawnBoss(Run run, VanguardTable.Board board)
    {
        if (run.BossSpawned || run.MinorClears < board.Boss.Wave) return;
        PlaceNear(run, board, board.Boss.Id, 2, board.Boss.X, board.Boss.Y);
        run.BossSpawned = true;
    }
    private static int[][] Draw(int[][] pool)
    {
        int total = pool.Sum(row => row[5]);
        if (total <= 0) return [];
        int draw = Random.Shared.Next(total);
        foreach (var row in pool)
        {
            draw -= row[5];
            if (draw < 0) return [row.Take(5).ToArray()];
        }
        return [];
    }
    private static void AppendLoot(Run run, RewardGrantResult reward)
    {
        foreach (var item in reward.Rewards)
            run.Loot.Add(item.Genre == 4
                ? [item.Genre, item.Detail, item.Particular, item.Level, item.Count, item.ItemGuid]
                : [item.Genre, item.Detail, item.Particular, item.Level, item.Count]);
    }
    private bool RefreshWeek(Player player, State state, List<KeyValuePair<uint, int>> tasks)
    {
        // DateOnly day zero is Monday. Shift the local day boundary to 04:00.
        var today = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).AddHours(-4);
        int week = (DateOnly.FromDateTime(today.DateTime).DayNumber) / 7;
        if (week <= state.Week) return false;
        state.Week = week;
        foreach (var id in _table.MissionIds) SetTask(player, id, 0, tasks);
        return true;
    }
    private void AdvanceTasks(Player player, int type, List<KeyValuePair<uint, int>> tasks)
    {
        foreach (var id in _table.MissionIds)
        {
            var entry = _ctx.Missions.GetAchieveOther(id);
            if (entry is null || entry.AchieveType != type) continue;
            int bits = player.GetTask(18, id);
            int next = Math.Min(MissionFeature.ProgressOf(bits) + 1, entry.RequiredCount(true));
            SetTask(player, id, MissionFeature.ComposeTaskValue(next, MissionFeature.ClaimedOf(bits)), tasks);
        }
    }
    private static void SetTask(Player player, int id, int value, List<KeyValuePair<uint, int>> tasks)
    {
        if (player.GetTask(18, id) == value) return;
        player.SetTask(18, id, value);
        tasks.Add(new(Player.ComposeTaskId(18, id), value));
    }
    private JsonObject Act(State state, Player player) => new()
    {
        ["nActId"] = VanguardTable.Episode, ["nDiff"] = state.Active?.Diff ?? 0, ["nDiffMax"] = state.MaxDiff,
        ["nVigourPercent"] = VigourPercent(player),
        ["nWave"] = state.Active?.Wave ?? 0,
        ["nMaxWave"] = state.Active is { } run ? _table.Boards[run.Diff].Waves.Length : 0,
        ["bossCleared"] = state.Active?.BossCleared ?? false
    };
    private JsonObject Board(State state, Player player)
    {
        var run = state.Active!;
        var items = new JsonArray();
        foreach (var t in run.Tiles)
            items.Add(new JsonObject { ["nId"] = t.Id, ["nType"] = t.Type, ["tbPos"] = new JsonArray(t.X, t.Y) });
        for (int i = 0; i < 2; i++)
        {
            var t = run.Teams[i];
            items.Add(new JsonObject
            {
                ["nId"] = 999, ["nType"] = 1, ["nTeamId"] = i + 1, ["tbPos"] = new JsonArray(t.X, t.Y),
                ["tbCurHp"] = JsonSerializer.SerializeToNode(t.Health), ["tbMaxHp"] = new JsonArray(HealthScale, HealthScale, HealthScale),
                ["tbCurMp"] = new JsonArray(t.Shield), ["tbMaxMp"] = new JsonArray(HealthScale), ["nEnery"] = t.Energy,
                ["tbBuff"] = t.Buff == 0 ? null : new JsonArray(t.Buff)
            });
        }
        return new JsonObject { ["tbAct"] = Act(state, player), ["tbObj"] = items, ["tbItem"] = JsonSerializer.SerializeToNode(run.Loot) };
    }
    private static int Int(JsonObject? obj, string key, int fallback = 0) => Int(obj?[key], fallback);
    private static int Int(JsonNode? node, int fallback = 0) => node is JsonValue v && v.TryGetValue<int>(out var n) ? n : fallback;
    private Task Error(ClientSession session, int cmd, int code, JsonObject? request)
    {
        Send(session, cmd, new JsonObject { ["nErr"] = code, ["action"] = request?["action"]?.DeepClone(),
            ["battleToken"] = request?["battleToken"]?.DeepClone() });
        return Task.CompletedTask;
    }
    private void Send(ClientSession session, int cmd, JsonObject body)
    {
        if (cmd == FightEndCmd) _ctx.LuaCalls.CallClient(session, 252, new { sCmd = cmd, tbParam = body });
        else _ctx.LuaCalls.CallClient(session, cmd, body);
    }
}
