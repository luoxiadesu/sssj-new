using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal sealed class WarChessActReplay(GameFeatureContext ctx)
{
    private const string SaveKey = "warChessActReplayV1";
    private const int EnterCmd = 536;
    internal const int PassCmd = 537;
    internal const int FailCmd = 538;
    private readonly ConditionalWeakTable<ClientSession, string> _attemptOwners = new();
    private WarChessReplayTable _table = null!;

    internal void Install()
    {
        _table = WarChessReplayTable.Load(Path.GetFullPath(ctx.Options.SettingDirectory));
        ctx.MapLuaCall(EnterCmd, Handle);
        ctx.MapLuaCall(PassCmd, Handle);
        ctx.MapLuaCall(FailCmd, Handle);
        new WarChessBoardReplay(ctx, _table).Install();
    }

    private static int Read(JsonObject? data, string key) =>
        data?[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;

    private Task Handle(ClientSession session, int cmd, JsonNode? param)
    {
        if (session.Tag is not Player player || param is not JsonObject request) return Task.CompletedTask;
        int season = Read(request, "nId"), stageId = Read(request, "nLevelId");
        int formation = Read(request, "nFormationId");
        if (!_table.Seasons.ContainsKey(season)
            || !_table.Stages.TryGetValue((season, stageId), out var stage) || stage.Type is not (0 or 1 or 2))
            return Error(session, cmd);
        if (stage.Type == 2)
            formation = 0; // A story node has no combat formation.
        else if (formation <= 0)
            return Error(session, cmd, 10);

        lock (player)
        {
            var root = player.Extra.GetValueOrDefault(SaveKey)?.DeepClone() as JsonObject ?? new JsonObject();
            var seasonState = root[season.ToString()] as JsonObject ?? new JsonObject();
            if (seasonState.Parent is null) root[season.ToString()] = seasonState;
            var clears = seasonState["clears"] as JsonObject ?? new JsonObject();
            if (clears.Parent is null) seasonState["clears"] = clears;
            var attempt = seasonState["attempt"] as JsonObject;
            bool active = attempt is not null && attempt["result"] is null;

            int encounter = player.GetTask(97, 203);
            int board = player.GetTask(97, 201);
            int boss = (encounter >> 6) & 31;
            int team = (encounter >> 1) & 31;
            bool matchesAttempt = attempt is not null && Read(attempt, "stage") == stageId
                && (stage.Type == 2 || Read(attempt, "formation") == formation)
                && (stage.Type != 1 || Read(attempt, "board") == board && Read(attempt, "encounter") == encounter);
            WarChessMap? map = null;
            if (stage.Type == 1 && (cmd == EnterCmd || active))
            {
                if (team is not (1 or 2) || formation != 5105 + team)
                    return Error(session, cmd, 10);
                if (!_table.Maps.TryGetValue((board & 1023, (board >> 10) & 1023, board >> 20), out map)
                    || boss <= 0 || boss > map.Bosses.Count
                    || !_table.Bosses.TryGetValue(map.Bosses[boss - 1][2], out var definition)
                    || definition.Season != season || definition.Stage != stageId)
                    return Error(session, cmd);
            }

            if (cmd == EnterCmd)
            {
                if (stage.Cost < 0 || stage.Type != 1 && stage.Previous.Any(id => id > 0 && player.GetTask(97, 110 + season * 1000 + id) == 0))
                    return Error(session, cmd);
                string owner = _attemptOwners.GetValue(session, _ => Guid.NewGuid().ToString("N"));
                bool sameSession = active && attempt!["owner"]?.ToString() == owner;
                if (sameSession && !matchesAttempt)
                    return Error(session, cmd, 2);
                if (!active || !matchesAttempt)
                {
                    if (stage.Type != 2)
                    {
                        ChapterHandler.SnapshotMainCards(player, request, out bool validFormation);
                        if (!validFormation) return Error(session, cmd, 10);
                    }
                    using var mutation = new ActivityMutation(player);
                    int previousVigour = player.Vigour;
                    if (active) RefundAttempt(player, attempt!);
                    if (ctx.Options.SpendVigour && !player.TrySpendVigour(stage.Cost))
                        return Error(session, cmd, 5);
                    attempt = new JsonObject
                    {
                        ["stage"] = stageId, ["formation"] = formation,
                        ["board"] = board, ["encounter"] = encounter,
                        ["token"] = Guid.NewGuid().ToString("N"),
                        ["owner"] = owner,
                        ["spent"] = ctx.Options.SpendVigour ? stage.Cost : 0,
                    };
                    seasonState["attempt"] = attempt;
                    if (!Persist(player, root)) return Error(session, cmd);
                    mutation.Commit();
                    if (previousVigour != player.Vigour) GameNotify.PushMoney(session, player, MoneyType.Vigour);
                }
                else if (!sameSession)
                {
                    // Re-entering an unfinished attempt keeps its token and its original stamina charge.
                    using var mutation = new ActivityMutation(player);
                    attempt!["owner"] = owner;
                    if (!Persist(player, root)) return Error(session, cmd, 2);
                    mutation.Commit();
                }
                return Reply(session, cmd, new
                {
                    tbData = new { nId = season, nLevelId = stageId, nFormationId = formation },
                    battleToken = attempt!["token"]!.GetValue<string>(),
                });
            }

            if (attempt is null || Read(attempt, "stage") != stageId
                || stage.Type != 2 && Read(attempt, "formation") != formation
                || active && !matchesAttempt
                || request["battleToken"] is not JsonValue tokenValue || !tokenValue.TryGetValue<string>(out var token)
                || token != attempt["token"]?.GetValue<string>())
                return Error(session, cmd);
            if (!active)
                return Read(attempt, "result") == cmd && attempt["reply"] is JsonObject stored
                    ? Reply(session, cmd, stored) : Error(session, cmd);

            if (cmd == PassCmd && stage.Type == 2
                && (request["bStory"] is not JsonValue story || !story.TryGetValue<bool>(out bool finished) || !finished))
                return Error(session, cmd);
            using var settlement = new ActivityMutation(player);
            var response = new JsonObject { ["battleToken"] = token, ["nError"] = 0 };
            var rewards = new RewardGrantResult();
            int progressKey = 110 + season * 1000 + stageId;
            bool refund = cmd == FailCmd && request["isExit"] is JsonValue exit && exit.TryGetValue<bool>(out bool exiting) && exiting;
            if (refund)
                RefundAttempt(player, attempt);
            var boardChanges = new List<KeyValuePair<uint, int>>();
            if (map is not null)
            {
                SetBoard(203, 0);
                if (cmd == PassCmd)
                {
                    int cells = (map.Size[0] + 1) * (map.Size[1] + 1);
                    for (int cell = 1; cell <= cells; cell++)
                        if (player.GetTask(97, 500 + cell) == 5 + boss) SetBoard(500 + cell, 0);
                    SetBoard(300 + boss, 0);
                    SetBoard(110 + (board & 1023) * 1000 + stageId, 1);
                    if (Enumerable.Range(1, map.Bosses.Count).All(index => player.GetTask(97, 300 + index) == 0))
                    {
                        SetBoard(206, 2 << 29);
                        int mapId = (board >> 10) & 1023;
                        int boardSeason = board & 1023, difficulty = board >> 20;
                        int passKey = WarChessBoardReplay.PassKey(boardSeason, mapId);
                        SetBoard(passKey, player.GetTask(97, passKey) | (1 << difficulty));
                        int roundKey = WarChessBoardReplay.RoundKey(boardSeason, mapId, difficulty);
                        int oldRounds = player.GetTask(97, roundKey), rounds = player.GetTask(97, 207) & 65535;
                        if (rounds > 0 && (oldRounds == 0 || rounds < oldRounds)) SetBoard(roundKey, rounds);
                        // Local replay scoring gives each distinct hard map 40,000 points.
                        if (difficulty == 2)
                        {
                            int scoreKey = 320 + boardSeason * 1000 + mapId;
                            SetBoard(scoreKey, Math.Max(40000, player.GetTask(97, scoreKey)));
                            Tower21Missions.SyncWarChessScore(player, ctx.Missions, boardChanges, boardSeason);
                        }
                        int missionId = (boardSeason == 1 ? 5815 : 5866) + (difficulty - 1) * 5 + mapId - 1;
                        if (mapId is >= 1 and <= 5 && ctx.Missions.GetAchieveOther(missionId) is { AchieveType: 261 })
                        {
                            int old = player.GetTask(18, missionId);
                            int value = MissionFeature.ComposeTaskValue(1, MissionFeature.ClaimedOf(old));
                            player.SetTask(18, missionId, value);
                            boardChanges.Add(new(Player.ComposeTaskId(18, missionId), value));
                        }
                    }
                }
                else if (!refund && Read(request, "bossLeftHp") is > 0 and <= 100)
                {
                    SetBoard(300 + boss, Math.Min(player.GetTask(97, 300 + boss), Read(request, "bossLeftHp") * 100));
                }
            }
            if (cmd == PassCmd)
            {
                string key = stageId.ToString();
                if (stage.Type != 1 && clears[key] is null && player.GetTask(97, progressKey) == 0)
                    ctx.Rewards.Grant(player, stage.First, RewardSource.FirstAward, rewards);
                ctx.Rewards.Grant(player, stage.Fixed, RewardSource.FixedAward, rewards);
                if (stage.Type != 1)
                {
                    clears[key] = true;
                    SetBoard(progressKey, 1);
                }
                if (stage.Type == 0)
                {
                    Tower21Missions.ActPassed(player, ctx.Missions, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), boardChanges, 21 + season);
                }
                response["tbData"] = System.Text.Json.JsonSerializer.SerializeToNode(rewards.ToAwardTuples());
            }
            attempt["result"] = cmd;
            attempt["reply"] = response;
            if (!Persist(player, root)) return Error(session, cmd);
            settlement.Commit();
            if (refund && Read(attempt, "spent") > 0) GameNotify.PushMoney(session, player, MoneyType.Vigour);
            if (cmd == PassCmd)
                GameNotify.PushRewards(session, player, rewards);
            if (boardChanges.Count > 0) GameNotify.PushTaskValues(session, boardChanges);
            return Reply(session, cmd, response);

            void SetBoard(int key, int value)
            {
                player.SetTask(97, key, value);
                boardChanges.Add(new(Player.ComposeTaskId(97, key), value));
            }
        }
    }

    private static void RefundAttempt(Player player, JsonObject attempt)
    {
        int spent = Math.Max(0, Read(attempt, "spent"));
        player.SetMoney(MoneyType.Vigour, (int)Math.Min(int.MaxValue, (long)player.Vigour + spent));
    }

    private bool Persist(Player player, JsonObject root)
    {
        player.Extra[SaveKey] = root;
        try { ctx.Store.SaveRequired(player); return true; }
        catch (IOException) { return false; }
    }

    private Task Error(ClientSession session, int cmd, int code = 1) => Reply(session, cmd, new { nError = code });

    private Task Reply(ClientSession session, int cmd, object payload)
    {
        ctx.LuaCalls.CallClient(session, cmd, payload);
        return Task.CompletedTask;
    }
}
