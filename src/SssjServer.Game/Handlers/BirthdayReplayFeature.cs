using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

public sealed class BirthdayReplayFeature : IGameFeature, IGamePulseFeature
{
    internal const int TwinsGroup = 84;
    internal const int PuzzleGroup = 86;
    internal const int PuzzleState = 11;
    internal const int PuzzleAward = 1 << 21;
    private const int PuzzleMission = 16;
    internal const int PuzzleVersion = 21;
    private const string DailyKey = "twinBirthdayDay";
    private const string PuzzleDayKey = "twinBirthdayPuzzleDay";
    private GameFeatureContext _ctx = null!;
    private BirthdayReplayTable _table = null!;
    private TwinBirthdayPass _pass = null!;
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;
    public string Name => "生日祭矩阵和双子生日";

    public void Install(GameFeatureContext ctx)
    {
        _ctx = ctx;
        _pass = new TwinBirthdayPass(ctx);
        _table = BirthdayReplayTable.Load(Path.GetFullPath(ctx.Options.SettingDirectory), ctx.Missions);
        ctx.Missions.BirthdayReplayMissions = _table.Parties.Values.SelectMany(grid => grid[0].Missions)
            .Concat(_table.DailyMissions).Concat(_table.OtherMissions).Concat(_table.PuzzleMissions).Distinct()
            .Select(ctx.Missions.GetAchieveOther).OfType<MissionEntry>().ToArray();
        ctx.AddFunctionCoHandler("NormalActivityGetAward", ClaimParty);
        ctx.MapLuaCall(515, (session, cmd, arg) => RunTwins(session, cmd, arg, MakeCake));
        ctx.MapLuaCall(516, (session, cmd, arg) => RunTwins(session, cmd, arg, SendCake));
        ctx.MapLuaCall(517, (session, cmd, arg) => RunTwins(session, cmd, arg, ClaimBlessing));
        ctx.MapLuaCall(519, (session, cmd, arg) => RunTwins(session, cmd, arg, ClaimTwinMission));
        foreach (int command in new[] { 442, 443, 444, 445 }) ctx.MapLuaCall(command, RunPuzzle);
        foreach (int command in new[] { 341, 342, 343, 344 }) ctx.MapLuaCall(command, RunPass);
        ctx.MapLuaCall(518, (session, cmd, _) =>
        {
            if (session.Tag is Player player && _table.HasTwins)
            {
                RefreshDay(session, player);
                Apply(session, player, (changes, _, _) =>
                {
                    BirthdayProgress.RefreshDerived(_ctx.Missions, player, changes);
                    return [];
                });
                _ctx.LuaCalls.CallClient(session, cmd, new[]
                    { player.GetTask(TwinsGroup, 51), player.GetTask(TwinsGroup, 52), _table.MaxBlessing });
            }
            return Task.CompletedTask;
        });
        ctx.OnPlayerPrepare((_, player) => RefreshDay(null, player));
    }

    public void OnPlayerPulse(ClientSession session, Player player) => RefreshDay(session, player);

    private Task RunPass(ClientSession session, int cmd, JsonNode? arg)
    {
        if (session.Tag is not Player player || !_pass.IsActive) return Task.CompletedTask;
        var request = arg as JsonObject ?? new JsonObject();
        var rewards = Apply(session, player, (tasks, _, money) => _pass.Change(player, cmd, request, tasks, money));
        _ctx.LuaCalls.CallClient(session, cmd, new { Error = rewards is null ? 20074 : 0, Items = rewards?.ToAwardTuples() });
        return Task.CompletedTask;
    }

    private void RefreshDay(ClientSession? session, Player player)
    {
        if (!_table.HasTwins) return;
        lock (player)
        {
            int today = ActivityHubFeature.DateKey(Clock());
            int last = Number(player.Extra.GetValueOrDefault(DailyKey), 0);
            int puzzleDay = Number(player.Extra.GetValueOrDefault(PuzzleDayKey), 0);
            bool refreshPuzzle = _table.PuzzleMissions.Length != 0 && puzzleDay < today;
            if (last >= today && !refreshPuzzle && !_pass.NeedsRefresh(player)) return;
            using var tx = new ActivityMutation(player);
            var changed = new List<KeyValuePair<uint, int>>();
            try
            {
                if (_pass.IsActive) _pass.Refresh(player, changed);
                if (last < today)
                {
                    ResetMissions(player, changed, _table.DailyMissions);
                    int[] selected = _table.DailyMissions.ToArray();
                    Random.Shared.Shuffle(selected);
                    for (int i = 0; i < _table.DailyMissionCount; i++)
                        Set(player, changed, TwinsGroup, 61 + i, selected[i]);
                    player.Extra[DailyKey] = today;
                }
                if (refreshPuzzle)
                {
                    ResetMissions(player, changed, _table.PuzzleMissions);
                    if (player.GetTask(PuzzleGroup, PuzzleVersion) != 5)
                    {
                        Set(player, changed, PuzzleGroup, PuzzleState, 0);
                        Set(player, changed, PuzzleGroup, PuzzleVersion, 5);
                    }
                    int index = Random.Shared.Next(_table.PuzzleMissions.Length);
                    Set(player, changed, PuzzleGroup, PuzzleMission, _table.PuzzleMissions[index]);
                    player.Extra[PuzzleDayKey] = today;
                }
                _ctx.Store.SaveRequired(player);
                tx.Commit();
            }
            catch (Exception ex)
            {
                Log.Warn($"Birthday mission day refresh failed: {ex.Message}");
                return;
            }
            if (session is not null) GameNotify.PushTaskValues(session, changed);
        }
    }

    private static void ResetMissions(Player player, List<KeyValuePair<uint, int>> changed, int[] missions)
    {
        foreach (int id in missions) Set(player, changed, MissionTable.OtherGroup, id, 0);
    }

    private Task RunPuzzle(ClientSession session, int cmd, JsonNode? arg)
    {
        if (session.Tag is not Player player || arg is not JsonObject request || Number(request["nVer"]) != 5 ||
            (cmd != 445 && Number(request["nGroup"]) != 1) || _table.PuzzleMissions.Length == 0 ||
            _table.PuzzlePieces is < 1 or > 19 || _table.PuzzleCurrency <= 0 || _table.PuzzleAwards.Count == 0)
            return Task.CompletedTask;

        RefreshDay(session, player);
        int index = Number(request["nIndex"]);
        var rewards = Apply(session, player, (tasks, _, money) =>
        {
            int flags = player.GetTask(PuzzleGroup, PuzzleState);
            switch (cmd)
            {
                case 442:
                    if (index < 1 || index > _table.PuzzlePieces ||
                        (flags & (1 << index)) != 0 ||
                        !ShopFeature.TrySpendMoney(player, _table.PuzzleCurrency, 1, money))
                        throw new InvalidDataException("Puzzle piece cannot be unlocked");
                    Set(player, tasks, PuzzleGroup, PuzzleState, flags | (1 << index));
                    return [];
                case 443:
                    int mask = (1 << (_table.PuzzlePieces + 1)) - 2;
                    if ((flags & mask) != mask || (flags & PuzzleAward) != 0)
                        throw new InvalidDataException("Puzzle reward cannot be claimed");
                    Set(player, tasks, PuzzleGroup, PuzzleState, flags | PuzzleAward);
                    BirthdayProgress.Add(_ctx.Missions, player, 205, 1, tasks);
                    return _table.PuzzleAwards;
                case 444:
                    int id = Number(request["nTaskId"]);
                    var mission = _ctx.Missions.GetAchieveOther(id);
                    if ((flags & PuzzleAward) != 0 || !_table.PuzzleMissions.Contains(id) || id != player.GetTask(PuzzleGroup, PuzzleMission) ||
                        mission is null || !Complete(player, id))
                        throw new InvalidDataException("Puzzle mission is incomplete");
                    int value = player.GetTask(mission.Group, id);
                    if (MissionFeature.ClaimedOf(value) != 0)
                        throw new InvalidDataException("Puzzle mission already claimed");
                    Set(player, tasks, mission.Group, id, MissionFeature.ComposeTaskValue(MissionFeature.ProgressOf(value), 1));
                    return mission.Rewards;
                default:
                    return [];
            }
        });
        _ctx.LuaCalls.CallClient(session, cmd, new
        {
            nRet = rewards is null ? -5 : 0,
            nVer = 5,
            nGroup = 1,
            nIndex = index,
            tbAward = rewards is { Rewards.Count: > 0 } ? rewards.ToAwardTuples() : null,
        });
        return Task.CompletedTask;
    }

    private Task<bool> ClaimParty(ClientSession session, string _, JsonNode? parameter)
    {
        if (parameter is not JsonObject request || session.Tag is not Player player ||
            !_table.Parties.TryGetValue(Number(request["nActivityId"]), out var grid))
            return Task.FromResult(false);

        int activity = Number(request["nActivityId"]);
        int index = Number(request["nIndex"]);
        var slots = Enumerable.Range(1, activity == BirthdayReplayTable.Qianji2020ActivityId ? 7 : 6);
        int[] indices = index == -1 && request["bGetAll"]?.GetValueKind() == System.Text.Json.JsonValueKind.True
            ? slots.ToArray() : [index];
        var reply = new JsonObject { ["nType"] = 6, ["birthdayActivityId"] = activity, ["tbReward"] = new JsonArray() };
        var rewards = Apply(session, player, (changed, _, _) =>
        {
            if (indices.Any(i => !grid.ContainsKey(i)) ||
                (index == 0 && slots.Any(i => player.GetTask(25, activity * 10 + i) != 1)))
                throw new InvalidDataException("Birthday reward is not available");
            var awards = new List<int[]>();
            foreach (int key in indices)
            {
                var row = grid[key];
                if (player.GetTask(25, activity * 10 + key) != 0) continue;
                if (!row.Missions.All(id => Complete(player, id)))
                {
                    if (index == -1) continue;
                    throw new InvalidDataException("Birthday tasks are incomplete");
                }
                awards.AddRange(row.Awards);
                Set(player, changed, 25, activity * 10 + key, 1);
            }
            return awards;
        });
        if (rewards is null) reply["nError"] = 1;
        else reply["tbReward"] = JsonArrayFrom(rewards);
        _ctx.LuaCalls.CallClientFunction(session, "NormalActivityMsg", reply);
        return Task.FromResult(true);
    }

    private delegate IEnumerable<int[]> Mutation(List<KeyValuePair<uint, int>> tasks, List<Item> items, List<int> money);
    private delegate IEnumerable<int[]> TwinMutation(Player player, JsonNode? request,
        List<KeyValuePair<uint, int>> tasks, List<Item> items, List<int> money);

    private Task RunTwins(ClientSession session, int cmd, JsonNode? arg, TwinMutation change)
    {
        if (session.Tag is not Player player || !_table.HasTwins) return Task.CompletedTask;
        if (cmd == 519) RefreshDay(session, player);
        var rewards = Apply(session, player, (tasks, items, money) => change(player, arg, tasks, items, money));
        if (rewards is null)
            _ctx.LuaCalls.CallClientFunction(session, "BirthdayReplayError", new { });
        else
            _ctx.LuaCalls.CallClient(session, cmd, rewards.ToAwardTuples());
        return Task.CompletedTask;
    }

    private RewardGrantResult? Apply(ClientSession session, Player player, Mutation mutation)
    {
        lock (player)
        {
            using var tx = new ActivityMutation(player);
            var changed = new List<KeyValuePair<uint, int>>();
            var materials = new List<Item>();
            var money = new List<int>();
            RewardGrantResult result;
            try
            {
                var awards = mutation(changed, materials, money).ToArray();
                result = _ctx.Rewards.Grant(player, awards, RewardSource.Extra);
                if (result.Rewards.Count != awards.Length || player.Money.Values.Any(amount => amount < 0))
                    throw new InvalidDataException("Birthday reward could not be granted");
                if (changed.Count != 0 || materials.Count != 0 || money.Count != 0 || awards.Length != 0)
                    _ctx.Store.SaveRequired(player);
                tx.Commit();
            }
            catch (Exception ex)
            {
                Log.Warn($"Birthday activity transaction rejected: {ex.Message}");
                return null;
            }
            GameNotify.PushTaskValues(session, changed);
            GameNotify.PushItems(session, materials.Distinct().ToArray());
            GameNotify.PushMoney(session, player, money);
            GameNotify.PushRewards(session, player, result);
            return result;
        }
    }

    private IEnumerable<int[]> MakeCake(Player player, JsonNode? arg, List<KeyValuePair<uint, int>> tasks,
        List<Item> items, List<int> money)
    {
        var (cake, count) = ReadCake(arg, 1);
        var primary = _table.Cakes[cake.Materials[0]];
        var secondary = _table.Cakes[cake.Materials[2]];
        if (Take(player, primary.Item, checked(count * cake.Materials[1]), items) != 0)
            throw new InvalidDataException("Missing base ingredients");
        int missing = Take(player, secondary.Item, checked(count * cake.Materials[3]), items);
        int price = checked(missing * secondary.BuyCost);
        if (missing > 0 && (price <= 0 || !ShopFeature.TrySpendMoney(player, MoneyType.FreeDiamond, price, money)))
            throw new InvalidDataException("Missing cake ingredients");
        BirthdayProgress.Add(_ctx.Missions, player, 149, price, tasks);
        return [cake.Item.Append(count).ToArray()];
    }

    private IEnumerable<int[]> SendCake(Player player, JsonNode? arg, List<KeyValuePair<uint, int>> tasks,
        List<Item> items, List<int> money)
    {
        int girl = Position(arg, 1);
        if (girl is not (1 or 2)) throw new InvalidDataException("Unknown birthday twin");
        var (cake, count) = ReadCake(arg, 2);
        if (Take(player, cake.Item, count, items) != 0) throw new InvalidDataException("Missing birthday cakes");
        int previous = player.GetTask(TwinsGroup, 50 + girl);
        Set(player, tasks, TwinsGroup, 50 + girl,
            (int)Math.Clamp((long)previous + (long)count * cake.Blessing[girl - 1], 0, _table.MaxBlessing));
        return DrawCakePrizes(player, tasks, girl, checked(count * cake.Draws));
    }

    private IEnumerable<int[]> DrawCakePrizes(Player player, List<KeyValuePair<uint, int>> tasks, int girl, int draws)
    {
        int pool = _table.GirlPools[girl - 1];
        int cursor = girl * 100 + 1;
        var finite = _table.Pools[(pool, false)];
        var unlimited = _table.Pools[(pool, true)];
        for (int i = 0; i < draws; i++)
        {
            var available = finite.Select((prize, index) => (Prize: prize, Index: index))
                .Where(entry => player.GetTask(TwinsGroup, cursor + 1 + entry.Index) < entry.Prize.Stock).ToArray();
            if (available.Length == 0)
            {
                Set(player, tasks, TwinsGroup, cursor, 2);
                yield return Pick(unlimited, prize => prize.Weight).Award;
            }
            else
            {
                var entry = Pick(available, row => row.Prize.Weight);
                int key = cursor + 1 + entry.Index;
                Set(player, tasks, TwinsGroup, key, player.GetTask(TwinsGroup, key) + 1);
                yield return entry.Prize.Award;
            }
        }
    }

    private static T Pick<T>(IReadOnlyList<T> items, Func<T, int> weight)
    {
        int choice = Random.Shared.Next(items.Sum(weight));
        foreach (var item in items)
        {
            choice -= weight(item);
            if (choice < 0) return item;
        }
        throw new InvalidDataException("Missing birthday prize pool");
    }

    private IEnumerable<int[]> ClaimBlessing(Player player, JsonNode? arg, List<KeyValuePair<uint, int>> tasks,
        List<Item> items, List<int> money)
    {
        int mission = Position(arg, 1);
        if (Position(arg, 0) != 1 || !_table.Blessings.TryGetValue(mission, out var reward) ||
            player.GetTask(TwinsGroup, 50 + reward.Girl) < reward.Score || player.GetMoney(_table.Currency) < reward.Currency)
            throw new InvalidDataException("Blessing requirements are incomplete");
        int flags = player.GetTask(TwinsGroup, 53), bit = 1 << mission;
        if ((flags & bit) != 0) return [];
        Set(player, tasks, TwinsGroup, 53, flags | bit);
        return reward.Awards;
    }

    private IEnumerable<int[]> ClaimTwinMission(Player player, JsonNode? arg, List<KeyValuePair<uint, int>> tasks,
        List<Item> items, List<int> money)
    {
        int id = Number((arg as JsonObject)?["nId"]);
        var mission = _ctx.Missions.GetAchieveOther(id);
        bool daily = Enumerable.Range(61, _table.DailyMissionCount).Any(slot => player.GetTask(TwinsGroup, slot) == id);
        if (mission is null || (!daily && !_table.OtherMissions.Contains(id)) || !Complete(player, id))
            throw new InvalidDataException("Twin birthday mission is incomplete");
        int value = player.GetTask(mission.Group, id);
        if (MissionFeature.ClaimedOf(value) != 0) return [];
        Set(player, tasks, mission.Group, id, MissionFeature.ComposeTaskValue(
            Math.Max(MissionFeature.ProgressOf(value), MissionFeature.DerivedProgress(player, mission)), 1));
        return BirthdayMissionRewards(mission.Rewards);
    }

    private IEnumerable<int[]> BirthdayMissionRewards(IEnumerable<int[]> awards)
    {
        foreach (var award in awards)
        {
            if (award is not [8, 17, 1, 2, var count])
            {
                yield return award;
                continue;
            }
            var template = _ctx.ItemTemplates.Get(8, 17, 1, 2);
            if (template is null || !int.TryParse(template.ExtParam1, out int box) || _ctx.Rewards.Boxes is not { } boxes ||
                !boxes.Has(box))
                throw new InvalidDataException("Missing birthday baking box contents");
            foreach (var ingredient in boxes.Roll(box, count, 0, Random.Shared)) yield return ingredient;
        }
    }

    private bool Complete(Player player, int id)
    {
        var mission = _ctx.Missions.GetAchieveOther(id);
        return mission is not null && player.Level >= mission.Level &&
            Math.Max(MissionFeature.ProgressOf(player.GetTask(mission.Group, id)), MissionFeature.DerivedProgress(player, mission))
                >= mission.RequiredCount(true);
    }

    private (BirthdayReplayTable.Cake Cake, int Count) ReadCake(JsonNode? arg, int slot)
    {
        int count = Position(arg, slot + 1);
        if (Position(arg, 0) != 1 || count is < 1 or > 1000 ||
            !_table.Cakes.TryGetValue(Position(arg, slot), out var cake) || cake.Type != 1)
            throw new InvalidDataException("Invalid cake request");
        return (cake, count);
    }

    private static int Take(Player player, int[] item, int remaining, List<Item> changed)
    {
        if (remaining == 0) return 0;
        foreach (var stack in player.Items.Where(s => s.Genre == item[0] && s.Detail == item[1] &&
                     s.Particular == item[2] && s.Level == item[3] && s.Count > 0 && s.LockOn == 0).ToArray())
        {
            uint used = Math.Min((uint)remaining, stack.Count);
            stack.Count -= used;
            changed.Add(stack);
            if (stack.Count == 0) player.Items.Remove(stack);
            remaining -= (int)used;
            if (remaining == 0) break;
        }
        return remaining;
    }

    private static int Number(JsonNode? node, int fallback = -1) =>
        node is JsonValue value && value.TryGetValue<int>(out int number) ? number : fallback;
    private static int Position(JsonNode? node, int index) =>
        node is JsonArray args && args.Count > index ? Number(args[index]) : -1;

    internal static void Set(Player player, List<KeyValuePair<uint, int>> changes, int group, int key, int value)
    {
        if (player.GetTask(group, key) == value) return;
        player.SetTask(group, key, value);
        changes.Add(new(Player.ComposeTaskId(group, key), value));
    }

    private static JsonArray JsonArrayFrom(RewardGrantResult result) =>
        new(result.ToAwardTuples().Select(row => (JsonNode?)new JsonArray(
            row.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray())).ToArray());
}
