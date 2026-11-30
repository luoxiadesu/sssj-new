using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal sealed class Tower20Pond(GameFeatureContext ctx, int tower = 20)
{
    private int Group => tower switch { 3 or 7 => 9, 11 => 64, _ => 96 };
    private int Offset => tower switch { 3 => 3000, 7 => 3500, 11 => 7000, _ => 1201 };
    private int CurrentPond => Offset + 5;
    private int ResetCount => Offset + 6;
    private int RecordBase => Offset + 200;
    private const int SlotsPerPond = 20;
    private sealed record Prize(int[] Item, int Weight, int Count, bool Key, int Loop);
    private readonly Dictionary<int, List<Prize>> _ponds = new();
    private readonly Dictionary<int, (int Draws, int Cost, int Money)> _prices = new();

    internal void Install()
    {
        Load();
        var pools = new Dictionary<int, Tower20Pond> { [20] = this };
        foreach (int id in new[] { 3, 7, 11 })
        {
            var pool = new Tower20Pond(ctx, id);
            pool.Load();
            pools.Add(id, pool);
        }
        ctx.MapLuaCall(177, (session, cmd, value) => Find(value)?.Draw(session, cmd, value) ?? Task.CompletedTask);
        ctx.MapLuaCall(178, (session, cmd, value) => Find(value)?.Reset(session, cmd, value) ?? Task.CompletedTask);
        Tower20Pond? Find(JsonNode? value) => value is JsonObject request ? pools.GetValueOrDefault(Read(request, "TowerId")) : null;
    }

    private void Load()
    {
        var setting = Path.GetFullPath(ctx.Options.SettingDirectory);
        string prefix = tower switch { 3 => "NodeTower", 7 => "SeventhTower", 11 => "EleventhTower", _ => "TwentiethTower" };
        var pools = SettingTable.Load(Path.Combine(setting, prefix + "Pond.txt"));
        var prices = SettingTable.Load(Path.Combine(setting, prefix + "PondToken.txt"));
        if (pools is null || prices is null) return;
        foreach (var row in pools.Rows)
        {
            int id = pools.Int(row, "PondId");
            if (id <= 0 || ChapterTable.ParseTuples(pools.Str(row, "OtherItem")).FirstOrDefault() is not { } award) continue;
            if (!_ponds.TryGetValue(id, out var entries)) _ponds[id] = entries = new();
            entries.Add(new(award,
                pools.Int(row, "Weight"), pools.Int(row, "Count"), pools.Int(row, "Key") == 1, pools.Int(row, "Loop")));
        }
        foreach (var row in prices.Rows)
            _prices[prices.Int(row, "Type")] = (prices.Int(row, "LotteryTimes"), prices.Int(row, "CastCount"),
                tower switch { 3 => 14, 7 => 21, 11 => 44, _ => prices.Int(row, "CostType") });
    }

    private static int Read(JsonObject request, string key) =>
        request[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;
    private int Record(int pond, int slot) => RecordBase + (pond - 1) * SlotsPerPond + slot + 1;

    private Task Draw(ClientSession session, int cmd, JsonNode? value)
    {
        if (session.Tag is not Player player || value is not JsonObject request || Read(request, "TowerId") != tower)
            return Task.CompletedTask;
        lock (player)
        {
            int pond = Read(request, "nPondId");
            if ((tower != 20 && player.GetTask(Group, Offset + 101) <= 0) ||
                pond != Math.Max(1, player.GetTask(Group, CurrentPond)) || !_ponds.TryGetValue(pond, out var entries)
                || !_prices.TryGetValue(Read(request, "nType"), out var price))
                return Reply(session, cmd, new { nTowerId = tower, nError = 1 });
            if (player.GetMoney(price.Money) < price.Cost)
                return Reply(session, cmd, new { nTowerId = tower, nError = 8 });

            int[] counts = entries.Select((_, slot) => player.GetTask(Group, Record(pond, slot))).ToArray();
            if (entries.Select((entry, slot) => Math.Max(0L, (long)entry.Count - counts[slot])).Sum() < price.Draws)
                return Reply(session, cmd, new { nTowerId = tower, nError = 1 });

            using var mutation = new ActivityMutation(player);
            player.AddMoney(price.Money, -price.Cost);
            var slots = new List<int>();
            var awards = new List<int[]>();
            var changes = new Dictionary<uint, int>();
            for (int draw = 0; draw < price.Draws; draw++)
            {
                // Local policy uses the configured weight for each remaining copy.
                int total = entries.Select((entry, slot) => entry.Weight * Math.Max(0, entry.Count - counts[slot])).Sum();
                int roll = Random.Shared.Next(total);
                for (int slot = 0; slot < entries.Count; slot++)
                {
                    var entry = entries[slot];
                    roll -= entry.Weight * Math.Max(0, entry.Count - counts[slot]);
                    if (roll >= 0) continue;
                    int task = Record(pond, slot);
                    player.SetTask(Group, task, ++counts[slot]);
                    changes[Player.ComposeTaskId(Group, task)] = counts[slot];
                    slots.Add(slot + 1);
                    awards.Add(entry.Item);
                    break;
                }
            }
            var granted = ctx.Rewards.Grant(player, awards, RewardSource.Extra);
            if (!Save(player, mutation))
                return Reply(session, cmd, new { nTowerId = tower, nError = 1 });
            GameNotify.PushMoney(session, player, price.Money);
            GameNotify.PushTaskValues(session, changes.ToArray());
            GameNotify.PushRewards(session, player, granted);
            return Reply(session, cmd, new { nTowerId = tower, tbItem = slots });
        }
    }

    private Task Reset(ClientSession session, int cmd, JsonNode? value)
    {
        if (session.Tag is not Player player || value is not JsonObject request || Read(request, "TowerId") != tower)
            return Task.CompletedTask;
        lock (player)
        {
            int pond = Read(request, "nPondId");
            if (pond != Math.Max(1, player.GetTask(Group, CurrentPond)) || !_ponds.TryGetValue(pond, out var entries))
                return Reply(session, cmd, new { nTowerId = tower, nResult = 1 });
            bool all = entries.Select((entry, slot) => player.GetTask(Group, Record(pond, slot)) >= entry.Count).All(x => x);
            bool key = entries.Select((entry, slot) => entry.Key && player.GetTask(Group, Record(pond, slot)) > 0).Any(x => x);
            if (!all && !key) return Reply(session, cmd, new { nTowerId = tower, nResult = 1 });

            using var mutation = new ActivityMutation(player);
            var changes = new List<KeyValuePair<uint, int>>();
            int next = pond;
            if (entries[0].Loop != 0)
            {
                next = pond + 1;
                if (!_ponds.ContainsKey(next)) return Reply(session, cmd, new { nTowerId = tower, nResult = 1 });
                Set(CurrentPond, next);
            }
            else
            {
                Set(ResetCount, checked(player.GetTask(Group, ResetCount) + 1));
                for (int slot = 0; slot < entries.Count; slot++) Set(Record(pond, slot), 0);
            }
            if (!Save(player, mutation))
                return Reply(session, cmd, new { nTowerId = tower, nResult = 1 });
            GameNotify.PushTaskValues(session, changes);
            return Reply(session, cmd, new { nTowerId = tower, nResult = 0, nPondId = next });

            void Set(int task, int count)
            {
                player.SetTask(Group, task, count);
                changes.Add(new(Player.ComposeTaskId(Group, task), count));
            }
        }
    }

    private bool Save(Player player, ActivityMutation mutation)
    {
        try
        {
            ctx.Store.SaveRequired(player);
            mutation.Commit();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"[tower{tower}] Failed to save lottery: {ex.Message}");
            return false;
        }
    }

    private Task Reply(ClientSession session, int cmd, object payload)
    {
        ctx.LuaCalls.CallClient(session, cmd, payload);
        return Task.CompletedTask;
    }
}
