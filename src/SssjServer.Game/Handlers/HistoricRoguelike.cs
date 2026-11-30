using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal sealed class HistoricRoguelike
{
    private const int Group = 34;
    private const int Story = 0, Difficulty = 1, Draw = 2, Selected = 3, Finished = 4;
    private const int Box = 1, Fate = 2, Battle = 3, Boss = 4;
    private const int DrawSlots = 20;
    private readonly int _tower;
    private readonly int _offset;
    private readonly int _tokenDetail;
    private readonly GameFeatureContext _ctx;
    private readonly TwentyFirstTowerTable _levels;
    private readonly Func<Player, bool> _active;
    private readonly Dictionary<int, Card> _cards = new();
    private readonly Dictionary<int, (int Type, int Value, int Count)> _buffs = new();
    private readonly Dictionary<int, List<int[]>> _roundAwards = new();
    private readonly Dictionary<int, (int Goal, List<int[]> Rewards)> _scoreAwards = new();
    private readonly Dictionary<int, (int Type, int Goal, List<int[]> Rewards)> _achieves = new();
    private sealed record Card(int Id, int Type, int Level, int[] Buffs, List<int[]> Awards);

    internal HistoricRoguelike(GameFeatureContext ctx, int tower, TwentyFirstTowerTable levels, Func<Player, bool> active)
    {
        _ctx = ctx;
        _tower = tower;
        _offset = Offset(tower);
        _tokenDetail = tower == 4 ? 25 : 35;
        _levels = levels;
        _active = active;
        string prefix = tower == 4 ? "Animalize" : "Eighth";
        var data = Table(prefix + "Card");
        if (data is not null)
            foreach (var row in data.Rows.Where(row => data.Int(row, "ActiveId") == tower))
            {
                int id = data.Int(row, "Id");
                int type = data.Int(row, "Type");
                string award = data.Str(row, "Award");
                _cards[id] = new(id, type, type is Battle or Boss && int.TryParse(award, out int level) ? level : 0,
                    type == Fate ? TwentyFirstTowerTable.Numbers(award) : [], type == Box ? Awards(award) : []);
            }
        var buffs = Table(prefix + "CardBuff");
        if (buffs is not null)
            foreach (var row in buffs.Rows.Where(row => buffs.Int(row, "BuffId") > 0))
                _buffs[buffs.Int(row, "BuffId")] = (buffs.Int(row, "EffectType"), buffs.Int(row, "Value"), buffs.Int(row, "Count"));
        var rounds = Table(prefix + "DiffAward");
        if (rounds is not null)
            foreach (var row in rounds.Rows.Where(row => rounds.Int(row, "ActiveId") == tower))
                _roundAwards[rounds.Int(row, "Diff")] = Awards(rounds.Str(row, "Awards"));
        var score = Table(prefix + "ScoreAward");
        if (score is not null)
            foreach (var row in score.Rows.Where(row => score.Int(row, "ActiveId") == tower))
                _scoreAwards[score.Int(row, "Id")] = (score.Int(row, "Score"), Awards(score.Str(row, "GDPL")));
        var achievements = Table(prefix + "Achieve");
        if (achievements is not null)
            foreach (var row in achievements.Rows.Where(row => achievements.Int(row, "ActiveId") == tower))
                _achieves[achievements.Int(row, "Id")] = (achievements.Int(row, "Type"), achievements.Int(row, "Count"),
                    Awards(achievements.Str(row, "GDPL")));
    }

    private SettingTable? Table(string name) => SettingTable.Load(Path.Combine(_ctx.Options.SettingDirectory, name + ".txt"));
    private List<int[]> Awards(string text) => TwentyFirstTowerTable.ParseLevelAwards(text, _tower);
    private static int Offset(int tower) => tower == 4 ? 1000 : 3000;
    private int Get(Player player, int task) => player.GetTask(Group, _offset + task);
    private void Set(Player player, List<KeyValuePair<uint, int>> changes, int task, int value) =>
        EarlierTowerMissions.Write(player, changes, Group, _offset + task, value);
    private int Stage(Player player) => Math.Max(1, Get(player, 4));
    private int Diff(Player player) => Math.Max(1, Get(player, 5));
    private int Unlock(Player player) => Math.Max(1, Get(player, 7) >> 1);
    private int SelectedIndex(Player player) => Enumerable.Range(0, 3).FirstOrDefault(i => (Get(player, 11 + i) & 1) != 0, -1);
    private Card? SelectedCard(Player player)
    {
        int slot = SelectedIndex(player);
        return slot < 0 ? null : _cards.GetValueOrDefault(Get(player, 11 + slot) >> 1);
    }

    internal bool CanEnter(Player player, RestoredTowerLevel level)
    {
        if (level.Type == 2)
            return level.Node == 0 && (Get(player, 34) & (1 << level.Id)) == 0 &&
                Get(player, 6) == Story && Stage(player) == level.Id;
        return Get(player, 6) == Selected && Get(player, 203) == 1 && level.Node == Diff(player)
            && SelectedCard(player) is { } card && card.Level == level.Id;
    }

    internal int EnergyCost(Player player, RestoredTowerLevel level) => Math.Max(0, level.Cost -
        Enumerable.Range(54, 41).Select(i => _buffs.GetValueOrDefault(Get(player, i) & 0xffff))
            .Where(buff => buff.Type == 2).Sum(buff => buff.Value));

    internal void RecordVictory(Player player, RestoredTowerLevel level, int energy, JsonNode? report,
        List<KeyValuePair<uint, int>> changes, RewardGrantResult rewards)
    {
        if (level.Type == 2)
        {
            Set(player, changes, 34, Get(player, 34) | (1 << level.Id));
            Set(player, changes, 6, Difficulty);
            return;
        }
        Set(player, changes, 201, Get(player, 201) + energy);
        int token = level.Fixed.Where(a => a.Length >= 5 && a[0] == 15 && a[1] == _tokenDetail).Sum(a => a[4]);
        if (report is JsonObject details)
            Add(player, changes, 1442, Math.Clamp(Read(details, "totalkillMonster"), 0, 5000));
        Consume(player, changes, SelectedCard(player)!);
        if (level.Type == 1)
        {
            Set(player, changes, 6, Finished);
            Set(player, changes, 10, 1);
            int diff = Diff(player);
            Set(player, changes, 7, (Math.Max(Unlock(player), Math.Min(5, diff + 1)) << 1) | 1);
            Set(player, changes, 1440, Get(player, 1440) | (1 << diff));
            Add(player, changes, 1441, 1);
            if (Get(player, 9) < 3) Add(player, changes, 1443, 1);
            if (_tower == 8)
                Tower21Missions.ActPassed(player, _ctx.Missions, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), changes, _tower);
            if (_roundAwards.TryGetValue(diff, out var awards))
            {
                _ctx.Rewards.Grant(player, awards, RewardSource.FixedAward, rewards);
                token += awards.Where(a => a.Length >= 5 && a[0] == 15 && a[1] == _tokenDetail).Sum(a => a[4]);
            }
        }
        else Offer(player, changes);
        Add(player, changes, 8, token);
        Add(player, changes, 202, token);
        SyncAchievements(player, changes);
    }

    private void Add(Player player, List<KeyValuePair<uint, int>> changes, int task, int value) =>
        Set(player, changes, task, (int)Math.Clamp((long)Get(player, task) + value, 0, 0x3fffffff));

    private void Consume(Player player, List<KeyValuePair<uint, int>> changes, Card card)
    {
        int count = Get(player, 9);
        if (count < DrawSlots) Set(player, changes, 14 + count, (card.Id << 1) | 1);
        Set(player, changes, 9, Math.Min(DrawSlots, count + 1));
        Set(player, changes, 203, 0);
    }

    private void Offer(Player player, List<KeyValuePair<uint, int>> changes)
    {
        var history = Enumerable.Range(14, DrawSlots).Select(i => _cards.GetValueOrDefault(Get(player, i) >> 1)).OfType<Card>().ToArray();
        var remaining = _cards.Values.Where(card => card.Type != Boss && !history.Any(old => old.Id == card.Id)).ToArray();
        var battles = remaining.Where(card => card.Type == Battle && !history.Any(old => old.Type == Battle && old.Level == card.Level)).ToArray();
        var boss = _cards.Values.First(card => card.Type == Boss);
        bool bonusBoss = Enumerable.Range(54, 41).Any(i => _buffs.GetValueOrDefault(Get(player, i) & 0xffff).Type == 5);
        var choices = new List<Card>();
        if (battles.Length == 0 || Get(player, 9) >= 12 || bonusBoss)
            choices.Add(boss);
        else
        {
            choices.Add(battles[Random.Shared.Next(battles.Length)]);
            if (history.Any(card => card.Type == Battle)) choices.Add(boss);
            choices.AddRange(remaining.Where(card => card.Type is Box or Fate).OrderBy(_ => Random.Shared.Next()).Take(3 - choices.Count));
        }
        var shuffled = choices.OrderBy(_ => Random.Shared.Next()).ToArray();
        for (int slot = 0; slot < 3; slot++) Set(player, changes, 11 + slot, (shuffled.ElementAtOrDefault(slot)?.Id ?? 0) << 1);
        Set(player, changes, 6, Draw);
    }

    private object[] Cards(Player player) => Enumerable.Range(11, 3)
        .Select(slot => Get(player, slot)).Select(value => (object)new { CardId = value >> 1, Type = value & 1 }).ToArray();

    internal Task Handle(ClientSession session, int cmd, JsonObject request)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        lock (player)
        {
            using var mutation = new ActivityMutation(player);
            var changes = new List<KeyValuePair<uint, int>>();
            var rewards = new RewardGrantResult();
            object response = new { nError = 0 };
            if (cmd == 64 && Get(player, 6) == Difficulty && Read(request, "Diff") is var diff && diff >= 1 && diff <= Unlock(player))
            {
                Set(player, changes, 5, diff);
                Offer(player, changes);
                response = new { Error = 0, Diff = diff, tbRandom = Cards(player) };
            }
            else if (cmd == 65 && Get(player, 6) == Draw && Read(request, "Index") is >= 1 and <= 3
                && (Get(player, 10 + Read(request, "Index")) >> 1) > 0)
            {
                int slot = 10 + Read(request, "Index");
                Set(player, changes, slot, Get(player, slot) | 1);
                Set(player, changes, 6, Selected);
                response = Cards(player);
            }
            else if (cmd == 66 && Get(player, 6) == Selected && SelectedCard(player) is { } card)
            {
                if (card.Type is Battle or Boss)
                {
                    Set(player, changes, 203, 1);
                    response = new { cardId = card.Id, bNextRandom = false };
                }
                else
                {
                    if (card.Type == Box)
                    {
                        _ctx.Rewards.Grant(player, card.Awards, RewardSource.Extra, rewards);
                        int tokens = card.Awards.Where(a => a.Length >= 5 && a[0] == 15 && a[1] == _tokenDetail).Sum(a => a[4]);
                        Add(player, changes, 8, tokens);
                        Add(player, changes, 202, tokens);
                        Add(player, changes, 204, 1);
                        Set(player, changes, 1444, Math.Max(Get(player, 1444), Get(player, 204)));
                    }
                    else foreach (int buff in card.Buffs.Where(_buffs.ContainsKey))
                    {
                        int slot = Enumerable.Range(54, 41).FirstOrDefault(i => Get(player, i) == 0);
                        if (slot > 0) Set(player, changes, slot, buff);
                    }
                    Consume(player, changes, card);
                    Offer(player, changes);
                    response = new { bNextRandom = true, tbAward = rewards.ToAwardTuples() };
                }
            }
            else if (cmd == 67 && Get(player, 6) == Finished)
            {
                int stage = Math.Min(1000000, Stage(player) + 1);
                ClearRound(player, changes);
                Set(player, changes, 4, stage);
                Set(player, changes, 6, _levels.VariantLevels.ContainsKey((0, stage)) ? Story : Difficulty);
            }
            else if (cmd == 68)
            {
                SyncAchievements(player, changes);
                var awards = new List<int[]>();
                foreach (var (id, tier) in _scoreAwards.Where(p => p.Value.Goal <= Get(player, 8) && Get(player, 230 + p.Key) == 0))
                {
                    Set(player, changes, 230 + id, 1);
                    awards.AddRange(tier.Rewards);
                }
                foreach (var (id, tier) in _achieves.Where(p => Get(player, 100 + p.Key) >> 1 >= p.Value.Goal &&
                    (Get(player, 100 + p.Key) & 1) == 0))
                {
                    Set(player, changes, 100 + id, Get(player, 100 + id) | 1);
                    awards.AddRange(tier.Rewards);
                }
                _ctx.Rewards.Grant(player, awards, RewardSource.Extra, rewards);
                response = new { tbAward = rewards.ToAwardTuples() };
            }
            else if (cmd == 69 && Get(player, 6) is Draw or Selected && !_active(player))
            {
                int fee = _ctx.Options.SpendVigour ? 5 : 0;
                if (player.Vigour < fee) return Reply(session, cmd, new { nError = 5 });
                player.SetMoney(MoneyType.Vigour, player.Vigour - fee);
                ClearRound(player, changes);
                Set(player, changes, 6, Difficulty);
            }
            else return Reply(session, cmd, new { Error = 1, nError = 1 });

            SyncAchievements(player, changes);
            EarlierTowerMissions.Sync(player, _ctx, _tower, changes);
            try { _ctx.Store.SaveRequired(player); mutation.Commit(); }
            catch (Exception ex)
            {
                Log.Warn($"[tower{_tower}] Failed to save round action {cmd}: {ex.Message}");
                return Reply(session, cmd, new { Error = 2, nError = 2 });
            }
            if (cmd == 69) GameNotify.PushMoney(session, player, MoneyType.Vigour);
            GameNotify.PushRewards(session, player, rewards);
            GameNotify.PushTaskValues(session, changes);
            return Reply(session, cmd, response);
        }
    }

    private void ClearRound(Player player, List<KeyValuePair<uint, int>> changes)
    {
        foreach (int task in Enumerable.Range(9, 25).Concat(Enumerable.Range(54, 41)).Concat(Enumerable.Range(201, 4)))
            Set(player, changes, task, 0);
    }

    private void SyncAchievements(Player player, List<KeyValuePair<uint, int>> changes)
    {
        foreach (var (id, rule) in _achieves)
        {
            int progress = rule.Type switch
            {
                1 => Get(player, 1441),
                2 => (Get(player, 1440) & (1 << rule.Goal)) != 0 ? rule.Goal : 0,
                3 => Get(player, 1442),
                6 => Get(player, 1443),
                7 => Get(player, 1444),
                _ => 0,
            };
            int old = Get(player, 100 + id);
            Set(player, changes, 100 + id, (Math.Max(old >> 1, Math.Min(rule.Goal, progress)) << 1) | (old & 1));
        }
    }

    internal static long MissionProgress(Player player, int tower, MissionEntry entry)
    {
        int offset = Offset(tower);
        return entry.Type switch
        {
            112 => player.GetTask(Group, offset + 1444) >= entry.Counts.ElementAtOrDefault(0) ? 1 : 0,
            113 => (player.GetTask(Group, offset + 1440) & (1 << entry.Counts.ElementAtOrDefault(1))) != 0 ? 1 : 0,
            114 => player.GetTask(Group, offset + 1441),
            115 => player.GetTask(Group, offset + 1443),
            138 => player.GetTask(Group, offset + 1442),
            _ => 0,
        };
    }

    private static int Read(JsonObject obj, string key) => int.TryParse(obj[key]?.ToString(), out int value) ? value : 0;

    private Task Reply(ClientSession session, int cmd, object data)
    {
        _ctx.LuaCalls.CallClient(session, cmd, data);
        return Task.CompletedTask;
    }
}
