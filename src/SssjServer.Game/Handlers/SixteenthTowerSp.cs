using System.Text.Json;
using System.Text.Json.Nodes;
using SssjServer.Core;

namespace SssjServer.Game.Handlers;

internal sealed class SixteenthTowerSp
{
    internal const int Group = 64;
    internal const int PassCount = 60100;
    internal const int PassTime = 60300;
    private const int FormationSaved = 60003;
    private const int Hp = 60010;
    private const int Shield = 60020;
    private const int Boss = 60200;
    private const int FightFormation = 5100;
    private const int ReserveCount = 5;
    private const string ResultKey = "tower16SpResult";
    private static readonly int[] SpStages = [5, 6, 7, 8];
    private static readonly int[] Sp4BossMissions = [3118, 3117, 3120, 3119];
    private readonly GameFeatureContext _ctx;
    private readonly Func<Player, bool> _hasActiveAttempt;

    private sealed record Result(string Token, int Stage, int Time, int[] Slots,
        int[] Blood, int ShieldPercent, bool? Saved = null);

    internal SixteenthTowerSp(GameFeatureContext ctx, Func<Player, bool> hasActiveAttempt)
    {
        _ctx = ctx;
        _hasActiveAttempt = hasActiveAttempt;
        ctx.MapLuaCall(510, SelectBoss);
        ctx.MapLuaCall(511, SaveFormation);
        ctx.MapLuaCall(512, Reset);
        ctx.MapLuaCall(513, SaveResult);
    }

    internal static string? PendingToken(Player player) =>
        ReadResult(player) is { Saved: null } result ? result.Token : null;

    private static Result? ReadResult(Player player)
    {
        try { return player.Extra.GetValueOrDefault(ResultKey)?.Deserialize<Result>(); }
        catch (JsonException) { return null; }
    }

    private static bool AllBossesSelected(Player player) =>
        SpStages.All(stage => player.GetTask(Group, Boss + stage) is >= 1 and <= 4);

    private static uint ReserveCard(Player player, int slot)
    {
        var formation = player.Formations.FirstOrDefault(f => f.Id == FightFormation + slot);
        return formation?.Slots.FirstOrDefault()?.MainCardGuid ?? 0;
    }

    internal static bool TryPrepareBattle(Player player, int stage, int formation, uint[] cards, out int[] slots)
    {
        slots = [];
        if (formation != FightFormation || !SpStages.Contains(stage) || !AllBossesSelected(player)
            || player.GetTask(Group, FormationSaved) != 1 || player.GetTask(Group, PassTime + stage) > 0)
            return false;
        var reserves = Enumerable.Range(1, ReserveCount).ToDictionary(slot => slot, slot => ReserveCard(player, slot));
        slots = cards.Select(card => reserves.FirstOrDefault(pair => pair.Value == card).Key).ToArray();
        return slots.Length is >= 1 and <= 3 && slots.All(slot => slot > 0 && player.GetTask(Group, Hp + slot) > 0);
    }

    internal bool RecordWin(Player player, int stage, int type, string token, int[] slots, JsonNode? report,
        List<KeyValuePair<uint, int>> changes)
    {
        if (report is not JsonObject obj) return false;
        if (type is 1 or 3)
        {
            int seconds = Integer(obj["time"]);
            if (seconds <= 0 || seconds > (type == 3 ? 400 : 300)) return false;
            if (type == 1)
            {
                int boss = player.GetTask(Group, Boss + stage);
                int shield = Integer(obj["shield"]);
                if (obj["blood"] is not JsonArray blood || slots.Length == 0 || blood.Count != slots.Length
                    || boss is < 1 or > 4 || shield is < 0 or > 100 || PendingToken(player) is not null)
                    return false;
                int[] percentages = blood.Select(Integer).ToArray();
                if (percentages.Any(value => value is < 0 or > 100)) return false;
                player.Extra[ResultKey] = JsonSerializer.SerializeToNode(new Result(token, stage, seconds, slots, percentages, shield));
                if (seconds <= 120) Mission(player, changes, 3111 + stage - 5);
                if (stage == 8) Mission(player, changes, Sp4BossMissions[boss - 1]);
            }
            else
            {
                int best = player.GetTask(Group, PassTime + stage);
                if (best <= 0 || seconds < best) Write(player, changes, PassTime + stage, seconds);
                if (seconds <= 240) Mission(player, changes, 3121);
                if (seconds <= 180) Mission(player, changes, 3122);
                Mission(player, changes, 3123, MissionFeature.ProgressOf(player.GetTask(18, 3123)) + 1L);
            }
        }
        Tower21Missions.ActPassed(player, _ctx.Missions, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), changes, 16);
        return true;
    }

    private Task SelectBoss(ClientSession session, int cmd, JsonNode? param) => Change(session, cmd, (player, changes) =>
    {
        if (param is not JsonArray { Count: 2 } args) return false;
        int stage = Integer(args[0]);
        int boss = Integer(args[1]);
        if (!SpStages.Contains(stage) || boss is < 1 or > 4 || player.GetTask(Group, PassCount + 4) <= 0
            || player.GetTask(Group, FormationSaved) != 0 || !CanConfigure(player))
            return false;
        Write(player, changes, Boss + stage, boss);
        return true;
    });

    private Task SaveFormation(ClientSession session, int cmd, JsonNode? _) => Change(session, cmd, (player, changes) =>
    {
        if (!CanConfigure(player) || player.GetTask(Group, PassCount + 4) <= 0 || !AllBossesSelected(player))
            return false;
        if (player.GetTask(Group, FormationSaved) == 1) return true;
        uint[] cards = Enumerable.Range(1, ReserveCount).Select(slot => ReserveCard(player, slot)).Where(id => id != 0).ToArray();
        if (cards.Length == 0 || cards.Distinct().Count() != cards.Length ||
            cards.Any(id => player.GetItem(id) is not { Genre: 1, Count: > 0 }))
            return false;
        for (int slot = 1; slot <= ReserveCount; slot++)
        {
            int percent = ReserveCard(player, slot) == 0 ? 0 : 100;
            Write(player, changes, Hp + slot, percent);
            Write(player, changes, Shield + slot, percent);
        }
        Write(player, changes, FormationSaved, 1);
        return true;
    });

    private Task Reset(ClientSession session, int cmd, JsonNode? _) => Change(session, cmd, (player, changes) =>
    {
        if (!CanConfigure(player)) return false;
        Write(player, changes, FormationSaved, 0);
        for (int slot = 1; slot <= ReserveCount; slot++)
        {
            Write(player, changes, Hp + slot, 0);
            Write(player, changes, Shield + slot, 0);
        }
        foreach (int stage in SpStages)
        {
            Write(player, changes, Boss + stage, 0);
            Write(player, changes, PassTime + stage, 0);
        }
        return true;
    });

    private Task SaveResult(ClientSession session, int cmd, JsonNode? param)
    {
        var obj = param as JsonObject;
        string? token = obj?["battleToken"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        return Change(session, cmd, (player, changes) =>
        {
            if (token is null || obj?["bSave"] is not JsonValue choice || !choice.TryGetValue<bool>(out bool save)
                || ReadResult(player) is not { } result || result.Token != token)
                return false;
            if (result.Saved.HasValue) return result.Saved == save;
            if (save)
            {
                for (int index = 0; index < result.Slots.Length; index++)
                {
                    Write(player, changes, Hp + result.Slots[index], result.Blood[index]);
                    Write(player, changes, Shield + result.Slots[index], result.ShieldPercent);
                }
                Write(player, changes, PassTime + result.Stage, result.Time);
                var times = SpStages.Select(stage => player.GetTask(Group, PassTime + stage)).ToArray();
                if (times.All(t => t > 0))
                {
                    int total = times.Sum();
                    if (total <= 480) Mission(player, changes, 3115);
                    if (total <= 300) Mission(player, changes, 3116);
                }
            }
            player.Extra[ResultKey] = JsonSerializer.SerializeToNode(result with { Saved = save });
            return true;
        }, token);
    }

    private bool CanConfigure(Player player) => !_hasActiveAttempt(player) && PendingToken(player) is null;

    private void Mission(Player player, List<KeyValuePair<uint, int>> changes, int id, long progress = 1) =>
        Tower21Missions.SetProgress(player, _ctx.Missions.GetAchieveOther(id), progress, changes);

    private Task Change(ClientSession session, int cmd, Func<Player, List<KeyValuePair<uint, int>>, bool> change, string? token = null)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        int error = 0;
        lock (player)
        {
            using var mutation = new ActivityMutation(player);
            var changes = new List<KeyValuePair<uint, int>>();
            if (!change(player, changes))
                error = 1;
            else
            {
                try
                {
                    _ctx.Store.SaveRequired(player);
                    mutation.Commit();
                }
                catch (Exception ex)
                {
                    Log.Warn($"[tower16] Failed to persist command {cmd}: {ex.Message}");
                    error = 2;
                }
                if (error == 0) GameNotify.PushTaskValues(session, changes);
            }
        }
        _ctx.LuaCalls.CallClient(session, cmd, new { nError = error, battleToken = token });
        return Task.CompletedTask;
    }

    private static int Integer(JsonNode? node) =>
        node is JsonValue value && int.TryParse(value.ToString(), out int number) ? number : -1;

    internal static void Write(Player player, List<KeyValuePair<uint, int>> changes, int key, long value)
    {
        int taskValue = (int)value;
        if (player.GetTask(Group, key) == taskValue) return;
        player.SetTask(Group, key, taskValue);
        changes.Add(new(Player.ComposeTaskId(Group, key), taskValue));
    }
}
