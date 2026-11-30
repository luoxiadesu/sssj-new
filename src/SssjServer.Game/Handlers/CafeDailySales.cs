using System.Text.Json.Nodes;

namespace SssjServer.Game.Handlers;

/// <summary>UI_CafeInfo's per-customer daily totals, separate from payout limits and visit reports.</summary>
internal static class CafeDailySales
{
    internal const string ExtraKey = "cafeDailySales";
    internal const int TaskGroup = 23;
    internal sealed record Update(JsonObject Ledger, List<KeyValuePair<uint, int>> Tasks);

    // UI_CafeInfo.GetTodaySaleData reads amount*1000 + GetLocalDay4AM()%1000.
    // Retain the full day separately to avoid reusing counters after a 1000-day gap.
    internal static bool TryPlan(Player player, IEnumerable<int> guestTypes, int day,
        int? soldTo, int[] gains, out Update update)
    {
        update = null!;
        int[] types = guestTypes.Distinct().Order().ToArray();
        if (day < 0 || types.Any(t => t <= 0 || t > (0xFFFF - 2) / 10)
            || (soldTo.HasValue && !types.Contains(soldTo.Value))
            || gains.Length != 3 || gains.Any(v => v < 0)) return false;
        var old = player.Extra.GetValueOrDefault(ExtraKey) as JsonObject;
        bool sameDay = int.TryParse(old?["day"]?.ToString(), out int recordedDay) && recordedDay == day;
        var oldGuests = sameDay ? old?["guests"] as JsonObject : null;
        var guests = new JsonObject();
        var tasks = new List<KeyValuePair<uint, int>>();
        foreach (int type in types)
        {
            var previous = oldGuests?[type.ToString()] as JsonArray;
            var totals = new JsonArray();
            for (int slot = 0; slot < 3; slot++)
            {
                int amount = 0;
                if (previous is not null && (previous.Count != 3
                    || !int.TryParse(previous[slot]?.ToString(), out amount) || amount < 0)) return false;
                long total = (long)amount + (soldTo == type ? gains[slot] : 0);
                long packed = total * 1000 + day % 1000;
                if (packed > int.MaxValue) return false;
                totals.Add((int)total);
                uint key = Player.ComposeTaskId(TaskGroup, type * 10 + slot);
                if (!player.Tasks.TryGetValue(key, out int current) || current != (int)packed)
                    tasks.Add(new(key, (int)packed));
            }
            guests[type.ToString()] = totals;
        }
        update = new(new JsonObject { ["day"] = day, ["guests"] = guests }, tasks);
        return true;
    }

    internal static bool Apply(Player player, Update update)
    {
        bool changed = player.Extra.GetValueOrDefault(ExtraKey)?.ToJsonString() != update.Ledger.ToJsonString();
        if (changed) player.Extra[ExtraKey] = update.Ledger;
        foreach (var pair in update.Tasks) player.Tasks[pair.Key] = pair.Value;
        return changed || update.Tasks.Count > 0;
    }
}
