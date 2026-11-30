using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal sealed class EleventhTowerProgress
{
    private readonly int _tower;
    private int Group => _tower == 11 ? 64 : 9;
    private int Offset => _tower switch { 3 => 3000, 7 => 3500, _ => 7000 };
    private int TokenDetail => _tower switch { 3 => 15, 7 => 33, _ => 71 };
    private int Score => Offset + 4;
    private int NodePass => Offset + 50;
    private int LevelPass => Offset + 100;
    private int Claimed => Offset + 20;
    private readonly GameFeatureContext _ctx;
    private readonly EleventhTowerPet _pet;
    private readonly Dictionary<int, (int[] Previous, int[] Levels)> _nodes = new();
    private readonly Dictionary<int, int> _actScoreLimits = new();
    private readonly Dictionary<int, (int Threshold, List<int[]> Rewards)> _points = new();

    internal EleventhTowerProgress(GameFeatureContext ctx, int tower)
    {
        _ctx = ctx;
        _tower = tower;
        string directory = Path.GetFullPath(ctx.Options.SettingDirectory);
        _pet = new EleventhTowerPet(ctx, directory, tower);
        string prefix = tower switch { 3 => "NodeTower", 7 => "SeventhTower", _ => "EleventhTower" };
        string pointFile = tower switch { 3 => "NodePointReward", 7 => "SeventhPointReward", _ => "EleventhPointReward" };
        var nodes = SettingTable.Load(Path.Combine(directory, prefix + "Node.txt"));
        if (nodes is not null)
            foreach (var row in nodes.Rows.Where(row => nodes.Int(row, "Id") == tower))
                _nodes[nodes.Int(row, "NodeId")] = (
                    TwentyFirstTowerTable.Numbers(nodes.Str(row, "PreNodeId")),
                    TwentyFirstTowerTable.Numbers(nodes.Str(row, "ContainLevel")));
        var act = SettingTable.Load(Path.Combine(directory, prefix + "ActScore.txt"));
        if (act is not null)
            foreach (var row in act.Rows.Where(row => act.Int(row, "Id") == tower))
                _actScoreLimits[act.Int(row, "LevelId")] = act.Int(row, "MaxScore");
        var points = SettingTable.Load(Path.Combine(directory, pointFile + ".txt"));
        if (points is not null)
            foreach (var row in points.Rows.Where(row => points.Int(row, "ActivityId") == tower))
                _points[points.Int(row, "RewardId")] = (points.Int(row, "Gold"),
                    ChapterTable.ParseTuples(points.Str(row, "Rewards")));
    }

    internal bool IsNodeOpen(Player player, int nodeId) => _nodes.TryGetValue(nodeId, out var node)
        && node.Previous.All(id => id == 0 || IsNodeComplete(player, id));

    private bool IsNodeComplete(Player player, int nodeId) => player.GetTask(Group, NodePass + nodeId) > 0
        || (_nodes.TryGetValue(nodeId, out var node) && node.Levels.Length > 0
            && node.Levels.All(id => player.GetTask(Group, LevelPass + id) > 0));

    internal (int Base, int Pet, int Card)? RecordVictory(Player player, RestoredTowerLevel level, JsonNode? report, int cardPercent,
        List<KeyValuePair<uint, int>> changes, RewardGrantResult rewards)
    {
        if (IsNodeComplete(player, level.Node))
            Write(player, changes, NodePass + level.Node, Math.Max(1, player.GetTask(Group, NodePass + level.Node)));
        if (level.Type != 0) return null;
        _pet.EnsureUnlocked(player, changes);
        int reported = (report as JsonObject)?["actScore"] is JsonValue value && value.TryGetValue<int>(out int score) ? score : 0;
        int earned = Math.Clamp(reported, 0, _actScoreLimits.GetValueOrDefault(level.Id));
        int bonus = earned * _pet.Bonus(player, 5) / 100;
        int cardBonus = earned * cardPercent / 100;
        Write(player, changes, Score, (int)Math.Min(int.MaxValue, (long)player.GetTask(Group, Score) + earned + bonus + cardBonus));
        int tokens = _pet.Bonus(player, 4);
        if (tokens > 0) _ctx.Rewards.Grant(player, [[15, TokenDetail, 1, 1, tokens]], RewardSource.Extra, rewards);
        return (earned, bonus, cardBonus);
    }

    internal EleventhTowerPet Pet => _pet;

    internal void PushPet(ClientSession session, Player player) => _pet.Push(session, player);

    internal Task Claim(ClientSession session, int cmd)
    {
        if (session.Tag is not Player player)
            return Task.CompletedTask;
        lock (player)
        {
            var available = _points.Where(pair => pair.Value.Threshold <= player.GetTask(Group, Score)
                && player.GetTask(Group, Claimed + pair.Key) == 0).OrderBy(pair => pair.Key).ToArray();
            if (available.Length == 0)
            {
                _ctx.LuaCalls.CallClient(session, cmd, new { res = false });
                return Task.CompletedTask;
            }
            using var mutation = new ActivityMutation(player);
            var changes = new List<KeyValuePair<uint, int>>();
            var reward = _ctx.Rewards.Grant(player, available.SelectMany(pair => pair.Value.Rewards), RewardSource.Extra);
            foreach (var pair in available) Write(player, changes, Claimed + pair.Key, 1);
            try
            {
                _ctx.Store.SaveRequired(player);
                mutation.Commit();
            }
            catch (Exception ex)
            {
                Log.Warn($"[tower{_tower}] Failed to save points claim: {ex.Message}");
                _ctx.LuaCalls.CallClient(session, cmd, new { res = false });
                return Task.CompletedTask;
            }
            GameNotify.PushRewards(session, player, reward);
            GameNotify.PushTaskValues(session, changes);
            _ctx.LuaCalls.CallClient(session, cmd, new { res = true, Reward = reward.ToAwardTuples() });
        }
        return Task.CompletedTask;
    }

    private void Write(Player player, List<KeyValuePair<uint, int>> changes, int key, int value) =>
        EarlierTowerMissions.Write(player, changes, Group, key, value);
}
