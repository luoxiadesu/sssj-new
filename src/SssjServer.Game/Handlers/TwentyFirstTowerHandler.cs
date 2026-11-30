using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

/// <summary>Local replay of towers 10 through 21 using their original levels.</summary>
internal sealed class TwentyFirstTowerHandler
{
    internal const int Group = 96;
    internal const int ProgressBase = 1801;
    internal const int SkillBase = 1711;
    private readonly int _towerId;
    private int ProgressGroup => _towerId switch { 1 or 3 or 5 or 7 or 13 => 9, 2 or 6 => 34,
        4 or 8 or 9 => 160, 10 or 11 or 12 or 15 or 16 => 64, _ => Group };
    private int ProgressOffset => _towerId switch { 1 => 1100, 2 => 0, 3 => 3100, 4 => 4000, 5 => 1500,
        6 => 2000, 7 => 3600, 8 => 8000, 9 => 2500, 10 => 2100, 11 => 7100, 12 => 8201, 13 => 2500, 14 => 101,
        15 => 3701, 16 => SixteenthTowerSp.PassCount, 17 => 401, 18 => 701, 19 => 1001, 20 => 1301, _ => ProgressBase };
    private int GoalOffset => _towerId switch { 1 or 10 or 14 => 10000, 5 or 6 or 11 or 17 => 20000,
        3 or 12 or 18 => 30000, 19 => 40000, 7 or 15 or 20 => 50000, _ => 60000 };
    private int SkillOffset => _towerId == 20 ? 1211 : SkillBase;
    private string RunKey => $"tower{_towerId}Run";
    private readonly GameFeatureContext _ctx;
    private readonly TwentyFirstTowerTable _table;
    private readonly CardTable _cards;
    private readonly PledgeTable _pledge;
    private readonly SixteenthTowerSp? _bossRush;
    private readonly EleventhTowerProgress? _fireworks;
    private readonly EarlierTowerCardBonus? _cardBonus;
    internal EleventhTowerProgress? Nodes => _fireworks;
    internal HistoricSwimwear? Swimwear { get; }
    internal HistoricRoguelike? Roguelike { get; }
    internal const string AttemptKey = "tower21Run";
    private sealed class Attempt
    {
        public Attempt() { }
        public int Level { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int Zone { get; set; }
        public int Formation { get; set; }
        public int Spent { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int WaivedEnergy { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int TokenMultiplier { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int CurrencySpent { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int TokenFlatBonus { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int TokenPercentBonus { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int ActScoreBonus { get; set; }
        public string Token { get; set; } = "";
        public bool Active { get; set; }
        public bool Cancelled { get; set; }
        public int ResultCmd { get; set; }
        public JsonObject? Reply { get; set; }
        public BattleMainCard[] Cards { get; set; } = Array.Empty<BattleMainCard>();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int[]? ReserveSlots { get; set; }
        public Dictionary<int,int> PledgeSteps { get; set; } = new();
    }

    // Replay tower 21 together with its own task page and exchange shop.
    internal const string EntryLua = "if ActivitiesConfig then ActivitiesConfig:OpenLocalElectronicWorld() end";
    internal TwentyFirstTowerHandler(GameFeatureContext ctx, int towerId = 21)
    {
        _ctx = ctx;
        _towerId = towerId;
        _table = TwentyFirstTowerTable.Load(Path.GetFullPath(ctx.Options.SettingDirectory), towerId);
        _cards = CardTable.Load(Path.GetFullPath(ctx.Options.SettingDirectory));
        _pledge = PledgeTable.Load(Path.GetFullPath(ctx.Options.SettingDirectory));
        if (towerId <= 15) _cardBonus = new EarlierTowerCardBonus(Path.GetFullPath(ctx.Options.SettingDirectory), towerId);
        if (towerId is 2 or 6) Swimwear = new HistoricSwimwear(ctx, towerId);
        if (towerId is 4 or 8) Roguelike = new HistoricRoguelike(ctx, towerId, _table, player => ReadAttempt(player) is { Active: true });
        ctx.MapFunction($"Tower{towerId}Cancel", Cancel);
        if (towerId == 21)
            ctx.OnPlayerLogin((session, player) => ctx.LuaCalls.CallClient(session,
                GmConsoleFeature.DoLuaStringCmd, new { luaStr = EntryLua }));
        else if (towerId == 20)
            new Tower20Pond(ctx).Install();
        else if (towerId == 16)
            _bossRush = new SixteenthTowerSp(ctx, player => ReadAttempt(player) is { Active: true });
        else if (towerId is 3 or 7 or 11)
            _fireworks = new EleventhTowerProgress(ctx, towerId);
    }

    internal static bool IsGet(JsonNode? node, int towerId = 21) => node is JsonArray args && Number(args, 0) == towerId;
    private static int ActivityType(int towerId) => towerId switch
    {
        4 or 8 => 9, 10 => 14, 2 or 6 or 15 => 7, 16 => 26, 3 or 7 or 11 or 20 or 21 => 4, _ => 2,
    };
    internal static bool IsRun(JsonNode? node, int towerId = 21) =>
        node is JsonArray args && Number(args, 0) == ActivityType(towerId) && Number(args, 1) == towerId;
    internal static bool IsEntry(JsonNode? node, int towerId = 21) => IsRun(node, towerId) ||
        (node is JsonArray args && Number(args, 0) == 2 && Number(args, 1) == towerId);

    internal Task Get(ClientSession session, int cmd, JsonNode? param)
    {
        if (session.Tag is Player player)
        {
            var reply = new JsonObject { ["ActivityType"] = ActivityType(_towerId), ["TowerId"] = _towerId };
            if (_bossRush is not null)
                lock (player) reply["pendingTower16Result"] = SixteenthTowerSp.PendingToken(player);
            if (_towerId <= 15)
                lock (player)
                {
                    if (ReadAttempt(player) is { Active: true } attempt)
                        reply["pendingEarlierBattle"] = attempt.Token;
                    if (Swimwear is not null) reply["tbExpParam"] = Swimwear.GetSummary(player);
                }
            _ctx.LuaCalls.CallClient(session, cmd, reply);
        }
        return Task.CompletedTask;
    }

    internal Task Enter(ClientSession session, int cmd, JsonNode? param)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        lock (player)
        {
            if (param is not JsonArray args || !ValidLevel(args, out var level, allowLegacyStory: true)
                || level.Cost < 0 || !HasRequiredItem(player, level.RequiredItem)
                || !CanEnterLevel(player, level))
                return Error(session, cmd, 1);

            if (_bossRush is not null && SixteenthTowerSp.PendingToken(player) is { } pendingResult)
            {
                _ctx.LuaCalls.CallClient(session, cmd, new { nError = 1, pendingTower16Result = pendingResult });
                return Task.CompletedTask;
            }
            int formation = Number(args, 4);
            if (formation <= 0) return Error(session, cmd, 10);
            BattleMainCard[] cards = [];
            int[] reserveSlots = [];
            if (level.Type != 2)
            {
                var mainCards = ChapterHandler.SnapshotMainCards(player,
                    new JsonObject { ["nFormationId"] = formation }, out bool validFormation);
                if (!validFormation) return Error(session, cmd, 10);
                if (_bossRush is not null && level.Type == 1 &&
                    !SixteenthTowerSp.TryPrepareBattle(player, level.Id, formation, mainCards, out reserveSlots))
                    return Error(session, cmd, 1);
                cards = mainCards.Select(id => BattleMainCard.From(player.GetItem(id)!)).ToArray();
            }

            var active = ReadAttempt(player);
            if (active is { Active: true } && active.Level == level.Id && active.Zone == level.Node && active.Formation == formation &&
                active.Cards.Select(card => card.Guid).SequenceEqual(cards.Select(card => card.Guid)))
                return ReplyEntry(session, cmd, active);

            string? replaceToken = args.Count > 5 && args[5] is JsonValue value &&
                value.TryGetValue<string>(out var token) ? token : null;
            if (active is { Active: true } && active.Token != replaceToken)
            {
                _ctx.LuaCalls.CallClient(session, cmd, new
                {
                    nError = 1, pendingTower21Token = _towerId == 21 ? active.Token : null,
                    pendingTower16Token = _towerId == 16 ? active.Token : null,
                    pendingTower20Token = _towerId == 20 ? active.Token : null,
                    pendingTower19Token = _towerId == 19 ? active.Token : null,
                    pendingTower18Token = _towerId == 18 ? active.Token : null,
                    pendingTower17Token = _towerId == 17 ? active.Token : null,
                    pendingEarlierTowerToken = _towerId <= 15 ? active.Token : null,
                    towerId = _towerId,
                    requestedLevel = level.Id, requestedFormation = formation,
                });
                return Task.CompletedTask;
            }
            if (replaceToken is not null && active is not { Active: true })
                return Error(session, cmd, 6);

            int before = player.Vigour;
            int available = (int)Math.Min(int.MaxValue, (long)before + (active is { Active: true } ? active.Spent : 0));
            var grind = PhoneGrindSettings.ForBattle(_ctx, player);
            int regularCost = _ctx.Options.SpendVigour ? Roguelike?.EnergyCost(player, level) ?? level.Cost : 0;
            int charge = grind.FreeEnergy ? 0 : regularCost;
            if (available < charge) return Error(session, cmd, 5);
            int extra = level.CurrencyCost.ElementAtOrDefault(1);
            int previousExtra = active is { Active: true } ? active.CurrencySpent : 0;
            const int challengePermit = 49;
            long remainingExtra = (long)player.GetMoney(challengePermit) + previousExtra - extra;
            if (remainingExtra < 0) return Error(session, cmd, 8);
            var bonus = _cardBonus?.Snapshot(player, formation) ?? default;
            var attempt = new Attempt
            {
                Level = level.Id, Zone = level.Node, Formation = formation, Active = true,
                Token = Guid.NewGuid().ToString("N"), Spent = charge, Cards = cards,
                WaivedEnergy = regularCost - charge,
                TokenMultiplier = grind.TokenMultiplier > 1 ? grind.TokenMultiplier : 0,
                ReserveSlots = reserveSlots.Length == 0 ? null : reserveSlots,
                CurrencySpent = extra,
                TokenFlatBonus = bonus.Flat,
                TokenPercentBonus = bonus.Percent,
                ActScoreBonus = bonus.Score,
                PledgeSteps = PledgeFeature.LoadStateStatic(player).Girls.ToDictionary(g => g.Key, g => g.Value.Step),
            };
            using var mutation = new ActivityMutation(player);
            if (available - charge != before) player.SetMoney(MoneyType.Vigour, available - charge);
            if (extra != previousExtra) player.SetMoney(challengePermit, (int)Math.Min(int.MaxValue, remainingExtra));
            try
            {
                SaveAttempt(player, attempt);
                _ctx.Store.SaveRequired(player);
                mutation.Commit();
            }
            catch (Exception ex)
            {
                Log.Warn($"[tower{_towerId}] Failed to save entry: {ex.Message}");
                return Error(session, cmd, 2);
            }
            if (player.Vigour != before) GameNotify.PushMoney(session, player, MoneyType.Vigour);
            if (extra != previousExtra) GameNotify.PushMoney(session, player, challengePermit);
            return ReplyEntry(session, cmd, attempt);
        }
    }

    private Task ReplyEntry(ClientSession session, int cmd, Attempt attempt)
    {
        var reply = new JsonObject
        {
            ["tbData"] = new JsonArray(ActivityType(_towerId), _towerId, attempt.Zone, attempt.Level),
            ["battleToken"] = attempt.Token,
            ["formationId"] = attempt.Formation,
        };
        if (attempt.ReserveSlots is { Length: > 0 })
            reply["reserveSlots"] = JsonSerializer.SerializeToNode(attempt.ReserveSlots);
        _ctx.LuaCalls.CallClient(session, cmd, reply);
        return Task.CompletedTask;
    }

    internal Task Pass(ClientSession session, int cmd, JsonNode? param)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        string? token = Token(param);
        lock (player)
        {
            if (param is not JsonArray args || !ValidLevel(args, out var level)
                || ReadAttempt(player) is not { } attempt || token is null || token != attempt.Token
                || attempt.Level != level.Id || attempt.Zone != level.Node || attempt.Formation != Number(args,4))
                return Error(session, cmd, 1, token);
            if (!attempt.Active)
            {
                if (attempt.Reply is null || attempt.ResultCmd != cmd) return Error(session, cmd, 1, token);
                _ctx.LuaCalls.CallClient(session, cmd, attempt.Reply);
                return Task.CompletedTask;
            }
            // Story callbacks send true; combat callbacks send the score/goal table.
            if (level.Type == 2 && (args.Count < 6 || args[5] is not JsonValue value
                || !value.TryGetValue<bool>(out bool story) || !story)) return Error(session, cmd, 1, token);
            if (level.Type != 2 && (args.Count < 6 || args[5] is not JsonObject && args[5] is not JsonArray))
                return Error(session, cmd, 1, token);

            using var mutation = new ActivityMutation(player);
            var changed = new List<KeyValuePair<uint, int>>();
            if (_bossRush is not null && level.Type != 2 &&
                !_bossRush.RecordWin(player, level.Id, level.Type, token, attempt.ReserveSlots ?? [], args[5], changed))
                return Error(session, cmd, 1, token);
            var rewards = new RewardGrantResult();
            int progressKey = ProgressOffset + level.Id + (Roguelike is null ? 0 : level.Node * 10);
            int previousPasses = player.GetTask(ProgressGroup, progressKey);
            bool first = previousPasses <= 0;
            if (first) _ctx.Rewards.Grant(player, level.First, RewardSource.FirstAward, rewards);
            _ctx.Rewards.Grant(player, level.Fixed.Where(item => !EarlierTowerMissions.IsTalentReward(_towerId, item)
                && (Swimwear is null || !Swimwear.IsProgressReward(item))), RewardSource.FixedAward, rewards);
            Swimwear?.RecordVictory(player, level, attempt.ActScoreBonus, changed, rewards);
            Roguelike?.RecordVictory(player, level, attempt.Spent, args.Count > 7 ? args[7] : null, changed, rewards);
            if (_cardBonus is not null && _towerId != 6 && (attempt.TokenFlatBonus > 0 || attempt.TokenPercentBonus > 0))
            {
                int detail = _cardBonus.TokenDetail;
                int tokens = rewards.Rewards.Where(reward => reward.Genre == 15 && reward.Detail == detail
                    && reward.Flag == RewardService.FlagFor(RewardSource.FixedAward)).Sum(reward => (int)reward.Count);
                int bonusTokens = attempt.TokenFlatBonus + tokens * attempt.TokenPercentBonus / 100;
                if (tokens > 0 && bonusTokens > 0)
                    _ctx.Rewards.Grant(player, [[15, detail, 1, 1, bonusTokens]], RewardSource.Extra, rewards);
            }
            if (!first && level.Type == 0 && Roguelike is null && Swimwear is null
                && attempt.TokenMultiplier is 2 or 3 && _table.Tokens.Count > 0)
            {
                int extraFactor = attempt.TokenMultiplier - 1;
                int fixedFlag = RewardService.FlagFor(RewardSource.FixedAward);
                var extraTokens = rewards.Rewards
                    .Where(item => item.Flag == fixedFlag &&
                        _table.Tokens.Contains((item.Genre, item.Detail, item.Particular, item.Level)))
                    .Select(item => new[] { (int)item.Genre, (int)item.Detail, (int)item.Particular, (int)item.Level,
                        (int)Math.Min(int.MaxValue, (long)item.Count * extraFactor) })
                    .ToArray();
                if (extraTokens.Length > 0) _ctx.Rewards.Grant(player, extraTokens, RewardSource.Extra, rewards);
            }
            int progress = _towerId is 10 or 12 or 15 or 16
                ? (int)Math.Clamp((long)previousPasses + 1, 1, int.MaxValue) : Math.Max(1, previousPasses);
            Write(player, changed, progressKey, progress);
            var newGoals = new JsonArray();
            if (_bossRush is null && level.Type == 3) CompleteGoals(player, level.Id, args[5], rewards, changed, newGoals);
            var actScore = _fireworks?.RecordVictory(player, level, args[5], attempt.ActScoreBonus, changed, rewards);
            if (_towerId is 10 or 15 && level.Type == 0) EarlierTowerMissions.Talent(player, _ctx, _towerId, level, changed, rewards);
            if (_bossRush is null && level.Type == 0 && (_towerId != 20 || level.Id != 21)
                && (_towerId != 2 || level.Id < 17) && _towerId != 8)
                Tower21Missions.ActPassed(player, _ctx.Missions, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), changed, _towerId);
            List<Item> synchronizedCards = [];
            if (level.Type is 0 or 1 or 3)
            {
                changed.AddRange(ChapterCombatProgress.RecordTowerVictory(_ctx.Missions,_pledge,player,attempt.Cards,attempt.PledgeSteps));
                BirthdayProgress.Add(_ctx.Missions, player, 103, 1, changed);
            BirthdayProgress.Add(_ctx.Missions, player, 122, 1, changed);
                BirthdayProgress.Add(_ctx.Missions, player, 24, attempt.Spent, changed);
                synchronizedCards = CardSynchronization.ApplyVictory(player, _cards, _ctx.Missions,
                    attempt.Cards, attempt.Spent + attempt.WaivedEnergy, changed);
            }
            if (_towerId <= 15) EarlierTowerMissions.Sync(player, _ctx, _towerId, changed);
            else if (_bossRush is null) Tower21Missions.SyncSp(player, _ctx.Missions, changed, _towerId);
            if (_towerId == 17) Tower21Missions.SyncTower17Items(player, _ctx.Missions, changed);
            if (_towerId == 18) Tower21Missions.SyncTower18Items(player, _ctx.Missions, changed);
            if (_towerId == 19) Tower21Missions.SyncTower19Card(player, _ctx.Missions, changed);
            if (_towerId == 20) Tower21Missions.SyncTower20Card(player, _ctx.Missions, changed);
            PlayerProgress.AddMasterExp(player, _ctx.PlayerExp, level.MasterExp);
            attempt.Active = false;
            attempt.ResultCmd = cmd;
            var data = new JsonArray();
            foreach (var reward in rewards.ToAwardTuples()) data.Add(new JsonArray(reward.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()));
            attempt.Reply = new JsonObject
            {
                ["tbData"] = data, ["nMasterExp"] = level.MasterExp, ["nCardExp"] = 0,
                ["newGoalIds"] = newGoals,
                ["battleToken"] = token,
            };
            if (_bossRush is not null && level.Type == 1) attempt.Reply["pendingTower16Result"] = token;
            if (actScore is { } score)
            {
                attempt.Reply["nGetScore"] = score.Base;
                attempt.Reply["nCardAddScore"] = score.Card;
                attempt.Reply["nPetAddScore"] = score.Pet;
            }
            try
            {
                SaveAttempt(player, attempt);
                _ctx.Store.SaveRequired(player);
                mutation.Commit();
            }
            catch (Exception ex)
            {
                Log.Warn($"[tower{_towerId}] Failed to save settlement: {ex.Message}");
                return Error(session, cmd, 1, token);
            }
            GameNotify.PushItems(session, synchronizedCards);
            GameNotify.PushRewards(session, player, rewards);
            GameNotify.PushTaskValues(session, changed);
            if (_fireworks is not null && level.Id == 1) _fireworks.PushPet(session, player);
            if (level.MasterExp > 0) GameNotify.PushLevelExp(session, player);
            _ctx.LuaCalls.CallClient(session, cmd, attempt.Reply);
        }
        return Task.CompletedTask;
    }

    private void CompleteGoals(Player player, int levelId, JsonNode? report, RewardGrantResult rewards,
        List<KeyValuePair<uint, int>> changes, JsonArray newGoals)
    {
        if (!_table.Goals.TryGetValue(levelId, out var goals)) return;
        int before = player.GetTask(ProgressGroup, GoalOffset + levelId);
        foreach (var goal in goals)
        {
            JsonNode? node = report is JsonObject obj ? obj[goal.Id.ToString()]
                : report is JsonArray array && goal.Id > 0 && goal.Id <= array.Count ? array[goal.Id - 1] : null;
            if (node is not JsonValue value || !value.TryGetValue<bool>(out bool reached) || !reached
                || player.GetTask(ProgressGroup, GoalOffset + levelId * 100 + goal.Id) > 0) continue;
            Write(player, changes, GoalOffset + levelId * 100 + goal.Id, 1);
            newGoals.Add(goal.Id);
        }
        int score = Math.Max(before, goals.Where(g => player.GetTask(ProgressGroup, GoalOffset + levelId * 100 + g.Id) > 0).Sum(g => g.Points));
        Write(player, changes, GoalOffset + levelId, score);
        if (_table.GoalRewards.TryGetValue(levelId, out var thresholds))
            foreach (var threshold in thresholds.Where(t => t.Points > before && t.Points <= score))
                _ctx.Rewards.Grant(player, threshold.Rewards, RewardSource.Extra, rewards);
    }

    internal Task Fail(ClientSession session, int cmd, JsonNode? param)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        string? token = Token(param);
        lock (player)
        {
            if (param is not JsonArray args || !ValidLevel(args, out var level)
                || ReadAttempt(player) is not { } attempt || token is null || token != attempt.Token
                || attempt.Level != level.Id || attempt.Zone != level.Node || attempt.Formation != Number(args,4))
                return Error(session, cmd, 1, token);
            if (!attempt.Active)
            {
                if (attempt.ResultCmd != cmd || attempt.Reply is null) return Error(session,cmd,1,token);
                _ctx.LuaCalls.CallClient(session,cmd,attempt.Reply);
                return Task.CompletedTask;
            }
            attempt.Active = false;
            attempt.ResultCmd = cmd;
            attempt.Reply = new JsonObject { ["battleToken"]=token };
            using var mutation = new ActivityMutation(player);
            try
            {
                SaveAttempt(player, attempt);
                _ctx.Store.SaveRequired(player);
                mutation.Commit();
            }
            catch (Exception ex)
            {
                Log.Warn($"[tower{_towerId}] Failed to save defeat: {ex.Message}");
                return Error(session, cmd, 2, token);
            }
            _ctx.LuaCalls.CallClient(session, cmd, attempt.Reply);
        }
        return Task.CompletedTask;
    }

    internal Task UpgradeSkill(ClientSession session, int cmd, JsonNode? param)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        lock (player)
        {
            if (param is not JsonArray args || Number(args, 0) != _towerId
                || !_table.Skills.TryGetValue(Number(args, 1), out var skill) || skill.Item.Length != 4)
                return Error(session, cmd, 1);
            int current = player.GetTask(Group, SkillOffset + skill.Id);
            if (current < 0 || current >= skill.Costs.Length)
                return Error(session, cmd, 1);
            int cost = skill.Costs[current];
            var item = skill.Item;
            if (cost <= 0) return Error(session, cmd, 1);
            var changedItems = new List<Item>();
            var removedItems = new List<Item>();
            bool currency = _ctx.ItemTemplates.TryGetMoneyId((uint)item[0], (uint)item[1], (uint)item[2], (uint)item[3], out int money);
            using var mutation = new ActivityMutation(player);
            if (currency)
            {
                if (player.GetMoney(money) < cost) return Error(session, cmd, 8);
                player.AddMoney(money, -cost);
            }
            else
            {
                var stacks = player.Items.Where(i => i.Genre == item[0] && i.Detail == item[1]
                    && i.Particular == item[2] && i.Level == item[3] && i.Count > 0).ToArray();
                if (stacks.Sum(i => (long)i.Count) < cost) return Error(session, cmd, 8);
                uint left = (uint)cost;
                foreach (var stack in stacks)
                {
                    uint used = Math.Min(stack.Count, left);
                    stack.Count -= used;
                    left -= used;
                    if (stack.Count == 0) { player.Items.Remove(stack); removedItems.Add(stack); }
                    else changedItems.Add(stack);
                    if (left == 0) break;
                }
            }
            var changes = new List<KeyValuePair<uint, int>>();
            Write(player, changes, SkillOffset + skill.Id, current + 1);
            try
            {
                _ctx.Store.SaveRequired(player);
                mutation.Commit();
            }
            catch (Exception ex)
            {
                Log.Warn($"[tower{_towerId}] Failed to save skill {skill.Id}: {ex.Message}");
                return Error(session, cmd, 2);
            }
            if (currency) GameNotify.PushMoney(session, player, money);
            if (removedItems.Count > 0) GameNotify.PushItemsRemoved(session, removedItems);
            if (changedItems.Count > 0) GameNotify.PushItems(session, changedItems);
            GameNotify.PushTaskValues(session, changes);
            _ctx.LuaCalls.CallClient(session, cmd, new { isOk = 1, skillId = skill.Id });
        }
        return Task.CompletedTask;
    }

    private static bool HasRequiredItem(Player player, int[] required) =>
        required.Length == 0 || required.Length == 5 && player.Items
            .Where(item => item.Genre == required[0] && item.Detail == required[1] &&
                item.Particular == required[2] && item.Level == required[3])
            .Sum(item => (long)item.Count) >= required[4];

    private bool HasPassedPrerequisite(Player player, int id, int nextType)
    {
        if (_bossRush is not null && nextType != 2 && _table.Levels.TryGetValue(id, out var level) && level.Type == 1)
            return player.GetTask(ProgressGroup, SixteenthTowerSp.PassTime + id) > 0;
        return player.GetTask(ProgressGroup, ProgressOffset + id) > 0;
    }

    private bool CanEnterLevel(Player player, RestoredTowerLevel level)
    {
        if (_fireworks is not null && !_fireworks.IsNodeOpen(player, level.Node)) return false;
        if (Roguelike is not null) return Roguelike.CanEnter(player, level);
        if (level.ScoreGate is [var prior, var minimum] && player.GetTask(ProgressGroup, ProgressOffset + prior) < minimum)
            return false;
        var before = level.Previous.Where(id => id > 0);
        return level.AnyPrevious && before.Any()
            ? before.Any(id => HasPassedPrerequisite(player, id, level.Type))
            : before.All(id => HasPassedPrerequisite(player, id, level.Type));
    }

    internal static bool IsSkillFor(JsonNode? node, int towerId) =>
        node is JsonArray args && Number(args, 0) == towerId;

    private bool ValidLevel(JsonArray args, out RestoredTowerLevel level, bool allowLegacyStory = false)
    {
        level = null!;
        if (Number(args, 1) != _towerId || (level = _table.FindLevel(Number(args, 2), Number(args, 3))!) is null
            || Number(args, 2) != level.Node) return false;
        int type = Number(args, 0);
        return type == ActivityType(_towerId) || (allowLegacyStory && type == 2 && level.Type == 2);
    }
    private static int Number(JsonArray args, int index) => index < args.Count
        && args[index] is JsonValue value && int.TryParse(value.ToString(), out int n) ? n : -1;
    private void Write(Player player, List<KeyValuePair<uint, int>> changes, int key, int value)
    {
        EarlierTowerMissions.Write(player, changes, ProgressGroup, key, value);
    }
    private Attempt? ReadAttempt(Player player)
    {
        try
        {
            var a=player.Extra.GetValueOrDefault(RunKey)?.Deserialize<Attempt>();
            if(a is null || _table.FindLevel(a.Zone, a.Level) is not { } level || a.Formation<=0
                || !Guid.TryParseExact(a.Token,"N",out _) || a.Spent<0 || a.Spent>level.Cost
                || a.WaivedEnergy < 0 || a.WaivedEnergy > level.Cost - a.Spent
                || a.CurrencySpent != level.CurrencyCost.ElementAtOrDefault(1))return null;
            a.Cards??=Array.Empty<BattleMainCard>();a.PledgeSteps??=new();
            a.Zone = level.Node;
            return a;
        }
        catch(JsonException){return null;}
    }
    private void SaveAttempt(Player player,Attempt attempt)=>player.Extra[RunKey]=JsonSerializer.SerializeToNode(attempt);
    private static string? Token(JsonNode? value)=>value is JsonArray { Count: >=10 } args
        && args[9] is JsonValue v && v.TryGetValue<string>(out string? token) && Guid.TryParseExact(token,"N",out _) ? token : null;
    private Task Cancel(ClientSession session,string function,JsonNode? value)
    {
        if(session.Tag is not Player player || value is not JsonObject request
            || request["battleToken"] is not JsonValue v || !v.TryGetValue<string>(out string? token))return Task.CompletedTask;
        lock(player)
        {
            var attempt=ReadAttempt(player);
            if(attempt is null || !attempt.Active || attempt.Token!=token)return Task.CompletedTask;
            int previous=player.Vigour;
            using var mutation = new ActivityMutation(player);
            attempt.Active=false;attempt.Cancelled=true;
            player.SetMoney(MoneyType.Vigour,(int)Math.Min(int.MaxValue,(long)previous+attempt.Spent));
            if (attempt.CurrencySpent > 0)
                player.SetMoney(49, (int)Math.Min(int.MaxValue, (long)player.GetMoney(49) + attempt.CurrencySpent));
            try
            {
                SaveAttempt(player, attempt);
                _ctx.Store.SaveRequired(player);
                mutation.Commit();
            }
            catch (Exception ex)
            {
                Log.Warn($"[tower{_towerId}] Failed to save exit refund: {ex.Message}");
                return Task.CompletedTask;
            }
            if(attempt.Spent>0)GameNotify.PushMoney(session,player,MoneyType.Vigour);
            if (attempt.CurrencySpent > 0) GameNotify.PushMoney(session, player, 49);
        }
        return Task.CompletedTask;
    }
    private Task Error(ClientSession session, int cmd, int code,string? token=null)
    {
        var reply=new JsonObject{["nError"]=code};if(token is not null)reply["battleToken"]=token;
        _ctx.LuaCalls.CallClient(session, cmd, reply);
        return Task.CompletedTask;
    }
}
