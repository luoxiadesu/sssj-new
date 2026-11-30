using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

public sealed partial class WeaponForgeFeature
{
    public const string FnSetWeaponCustomUp = "SetWeaponCustomUp";
    public const int TaskWeaponCustomChoice = 4001;
    public const int TaskWeaponCustomTime = 5001;

    // UI_WeaponSelected selects exactly two previewed four-stars. The packed value
    // stores pool entry IDs, not item template IDs or inventory GUIDs.
    internal static bool ValidWeaponChoice(WeaponGachaPool pool, int value)
    {
        int first = value & 0xFFFF, second = (int)((uint)value >> 16);
        bool Eligible(int id) => id > 0 && pool.Entries.TryGetValue(id, out var entry)
            && entry.Rarity == 4 && entry.IsPreview;
        return pool.JudgeType == 1 && first != second && Eligible(first) && Eligible(second);
    }

    // WeaponForge.lua:SetCustomUp changes only the conditional four-star weights.
    // Each selected entry receives .25; other four-stars share .5 equally.
    internal static List<(WeaponGachaEntry Entry, double Weight)> WeaponWeights(
        WeaponGachaPool pool, int star, int choice)
    {
        var entries = pool.Entries.Values.Where(e => e.Rarity == star).ToList();
        if (star == 4 && ValidWeaponChoice(pool, choice))
        {
            int first = choice & 0xFFFF, second = (int)((uint)choice >> 16);
            int others = entries.Count - 2;
            return entries.Select(e => (e, e.Id == first || e.Id == second ? .25
                : others > 0 ? .5 / others : 0)).ToList();
        }
        return entries.Select(e => (e, (double)Math.Max(0, e.RawRate))).ToList();
    }

    private Task OnSetWeaponCustomUp(ClientSession session, string function, JsonNode? param)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        var request = param as JsonObject;
        if (!GachaRequestLimits.TryInteger(request?["nId"], out int poolId)
            || poolId <= 0 || poolId > 0xFFFF - TaskWeaponCustomTime
            || request?["tbItems"] is not JsonArray { Count: 2 } items
            || !GachaRequestLimits.TryInteger(items[0], out int first)
            || !GachaRequestLimits.TryInteger(items[1], out int second)
            || first is <= 0 or > 0xFFFF || second is <= 0 or > 0xFFFF)
            return RejectWeaponSelection(session);

        lock (player)
        {
            var pool = _table.Get(poolId, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            int value = first | second << 16;
            int choiceKey = TaskWeaponCustomChoice + poolId;
            int timeKey = TaskWeaponCustomTime + poolId;
            int previous = player.GetTask(TaskGroup, choiceKey);
            int used = player.GetTask(TaskGroup, timeKey);
            if (pool is null || !ValidWeaponChoice(pool, value) || pool.SetUpNum <= 0 || used < 0)
                return RejectWeaponSelection(session);

            // Repeated confirmations of the same effective pair are idempotent,
            // including a retry after the final available selection was persisted.
            bool same = used > 0 && (previous == value || previous == (second | first << 16));
            if (!same)
            {
                if (used >= pool.SetUpNum) return RejectWeaponSelection(session);
                uint choiceId = Player.ComposeTaskId(TaskGroup, choiceKey);
                uint timeId = Player.ComposeTaskId(TaskGroup, timeKey);
                bool hadChoice = player.Tasks.ContainsKey(choiceId), hadTime = player.Tasks.ContainsKey(timeId);
                player.SetTask(TaskGroup, choiceKey, value);
                player.SetTask(TaskGroup, timeKey, used + 1);
                try { _ctx.Store.SaveRequired(player); }
                catch (Exception e)
                {
                    if (hadChoice) player.Tasks[choiceId] = previous; else player.Tasks.Remove(choiceId);
                    if (hadTime) player.Tasks[timeId] = used; else player.Tasks.Remove(timeId);
                    Log.Warn($"[session {session.Id}] SetWeaponCustomUp persist failed: {e.Message}");
                    return RejectWeaponSelection(session);
                }
            }

            // S2C.SetWeaponCustomUp closes the modal only after these task values
            // arrive, then rebuilds the preview and removes the blocking overlay.
            GameNotify.PushTaskValues(session, new[]
            {
                new KeyValuePair<uint, int>(Player.ComposeTaskId(TaskGroup, choiceKey), player.GetTask(TaskGroup, choiceKey)),
                new KeyValuePair<uint, int>(Player.ComposeTaskId(TaskGroup, timeKey), player.GetTask(TaskGroup, timeKey)),
            });
            _ctx.LuaCalls.CallClientFunction(session, FnSetWeaponCustomUp, new JsonObject { ["nId"] = poolId });
            Log.Info($"[session {session.Id}] SetWeaponCustomUp nId={poolId} items={first},{second} used={player.GetTask(TaskGroup, timeKey)} retry={same}");
        }
        return Task.CompletedTask;
    }

    private Task RejectWeaponSelection(ClientSession session)
    {
        _ctx.LuaCalls.CallClient(session, GmConsoleFeature.DoLuaStringCmd,
            new JsonObject { ["luaStr"] = "Game.Blocking.Hide()" });
        return Task.CompletedTask;
    }
}
