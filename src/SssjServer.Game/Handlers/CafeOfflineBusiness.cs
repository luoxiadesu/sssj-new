using System.Text.Json.Nodes;
using SssjServer.Core;

namespace SssjServer.Game.Handlers;

public sealed partial class CafeBizFeature
{
    internal const string BusinessKey = "cafeBusinessClock";
    internal const string OfflineReportKey = "cafeOfflineReportPending";
    internal Func<long> Clock = () => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private int ArrivalInterval(int level) => Math.Max(1, _cafe.LevelRowFor(level)?.CustomerInterval ?? 10);
    private void TouchBusiness(Player player, long now)
    {
        var old = player.Extra.GetValueOrDefault(BusinessKey) as JsonObject;
        player.Extra[BusinessKey] = new JsonObject
        {
            ["last"] = Math.Max(now, ReadLong(old?["last"])), ["away"] = false,
            ["nextArrival"] = Math.Max(now, ReadLong(old?["last"])) + ArrivalInterval(CafeFeature.ReadState(player, _cafe).Level)
        };
    }

    private void MarkAway(Player player, long now)
    {
        TouchBusiness(player, now);
        ((JsonObject)player.Extra[BusinessKey]!)["away"] = true;
    }

    // Keep a recent persisted checkpoint for abrupt disconnects, without simulating
    // guests while the real cafe scene owns their movement and drink callbacks.
    public void OnPlayerPulse(ClientSession session, Player player)
    {
        if (!GirlMoodRecovery.IsInCafe(session, player)) return;
        long last = ReadLong((player.Extra.GetValueOrDefault(BusinessKey) as JsonObject)?["last"]);
        if (Clock() - last >= 60) SaveCoffeeChange(session, player, () => { });
    }

    internal bool ReconcileBusiness(ClientSession session, Player player)
    {
        lock (player)
        {
            long now = Clock();
            var meta = player.Extra.GetValueOrDefault(BusinessKey) as JsonObject;
            long from = ReadLong(meta?["last"]);
            if (meta is null || from <= 0 || now <= from || GirlMoodRecovery.IsInCafe(session, player))
            {
                if (!SettleElapsedSeats(session, player)) return false;
                // Old saves have no trustworthy offline anchor: initialize it rather
                // than backdating their entire inventory to an invented timestamp.
                if (meta is null && !SaveCoffeeChange(session, player, () => { })) return false;
                if (meta?["away"]?.ToString() == "true" && !SaveCoffeeChange(session, player,
                    () => ((JsonObject)player.Extra[BusinessKey]!)["away"] = false, checkpoint: false)) return false;
            }
            else
            {
                int gold = player.GetMoney(GoldMoneyId), coin = player.GetMoney(CoffeeCoinMoneyId);
                if (!SaveCoffeeChange(session, player, () => ReplayOffline(session, player, from, now), checkpoint: false)) return false;
                if (gold != player.GetMoney(GoldMoneyId) || coin != player.GetMoney(CoffeeCoinMoneyId))
                    GameNotify.PushMoney(session, player, new[] { GoldMoneyId, CoffeeCoinMoneyId });
            }
            if (player.Extra.ContainsKey(OfflineReportKey)) PushReport(session, player);
            return true;
        }
    }

    private CafeFeature.CafeContent ContentAt(Player p, long time)
        => CafeFeature.ReadContent(p, CafeFeature.ReadState(p, _cafe), _cafe,
            CafeFeature.CafeDayIndex(DateTimeOffset.FromUnixTimeSeconds(time)));

    private void ReplayOffline(ClientSession session, Player player, long from, long until)
    {
        var initial = ContentAt(player, from);
        var meta = (JsonObject)player.Extra[BusinessKey]!;
        long nextArrival = Math.Max(from, ReadLong(meta["nextArrival"], from + ArrivalInterval(CafeFeature.ReadState(player, _cafe).Level)));
        long sequence = Math.Max(ReadLong(player.Extra.GetValueOrDefault("cafeCustomerSequence")),
            Math.Max(initial.Seats.Select(s => (long)(s.CustomerIdx ?? 0)).DefaultIfEmpty().Max(),
                     initial.Queue.Select(q => (long)q.CustomerIdx).DefaultIfEmpty().Max()));
        int completed = 0, events = 0;
        FillWaitingSeats(player, from);
        while (true)
        {
            if (++events > 50000) throw new InvalidOperationException("离线经营数据超出可处理规模，保留原状态");
            var state = CafeFeature.ReadState(player, _cafe);
            var content = ContentAt(player, from);
            long end = long.MaxValue;
            foreach (var seat in content.Seats.Where(s => s.CustomerIdx is not null))
                if (seat.StartTime > 0 && _cafe.Coffees.TryGetValue(seat.CoffeeType, out var coffee) && coffee.Time > 0)
                    end = Math.Min(end, Math.Max(from, checked(seat.StartTime + coffee.Time)));
            bool canArrive = content.Coffees.Count > 0 && content.Seats.Count > 0
                && content.Queue.Count < QueueCapFor(state.Level)
                && EligibleGuestWeights(_cafe, player, state.Level, content.Weights).Count > 0;
            long arrival = canArrive ? Math.Max(from, nextArrival) : long.MaxValue;
            long time = Math.Min(end, arrival);
            if (time == long.MaxValue || time > until) break;
            from = time;
            // Finish drinks before seating waiting/new guests at the same instant.
            content = ContentAt(player, time);
            foreach (var seat in content.Seats.Where(s => s.CustomerIdx is not null))
            {
                if (seat.StartTime <= 0 || !_cafe.Coffees.TryGetValue(seat.CoffeeType, out var coffee)
                    || coffee.Time <= 0 || seat.StartTime + coffee.Time > time) continue;
                if (!SettleDrink(session, DrinkOffCoffeeCmd, new JsonObject { ["customeridx"] = seat.CustomerIdx },
                    reply: false, atTime: time, persist: false))
                    throw new InvalidOperationException("离线咖啡收益无法完整结算，保留原状态");
                completed++;
            }
            FillWaitingSeats(player, time);
            if (arrival == time)
            {
                state = CafeFeature.ReadState(player, _cafe);content = ContentAt(player, time);
                var pool = EligibleGuestWeights(_cafe, player, state.Level, content.Weights);
                if (content.Coffees.Count > 0 && content.Queue.Count < QueueCapFor(state.Level) && pool.Count > 0)
                {
                    if (++sequence >= int.MaxValue) throw new InvalidOperationException("咖啡顾客编号已满");
                    long roll = (long)(OfflineRoll(player.Roleid, sequence, CafeFeature.CafeDayIndex(DateTimeOffset.FromUnixTimeSeconds(time)))
                        % (ulong)pool.Sum(g => (long)g.Weight));
                    int guest = pool[0].Id;
                    foreach (var entry in pool) { roll -= entry.Weight; if (roll < 0) { guest = entry.Id; break; } }
                    var queue = content.Queue.ToList();queue.Add(new(guest, (int)sequence, time));
                    CafeFeature.WriteState(player, state, CloneWith(content, queue: queue));
                    player.Extra["cafeCustomerSequence"] = (int)sequence;
                }
                nextArrival = checked(time + ArrivalInterval(state.Level));
                FillWaitingSeats(player, time);
            }
        }
        // Old days' payouts remain credited, but the current-day display starts at zero.
        int today = CafeFeature.CafeDayIndex(DateTimeOffset.FromUnixTimeSeconds(until));
        if (!CafeDailySales.TryPlan(player, _cafe.Guests.Keys, today, null, [0, 0, 0], out var daily))
            throw new InvalidOperationException("咖啡今日统计无法保存");
        CafeDailySales.Apply(player, daily);
        player.Extra[BusinessKey] = new JsonObject { ["last"] = until, ["away"] = false, ["nextArrival"] = Math.Max(until, nextArrival) };
        if (completed > 0) player.Extra[OfflineReportKey] = true;
    }

    private void FillWaitingSeats(Player player, long time)
    {
        while (true)
        {
            var state = CafeFeature.ReadState(player, _cafe);var content = ContentAt(player, time);
            var empty = content.Seats.FirstOrDefault(s => s.CustomerIdx is null);
            if (empty is null || content.Queue.Count == 0 || content.Coffees.Count == 0) return;
            var guest = content.Queue[0];var coffee = content.Coffees[0];
            var seats = content.Seats.ToList();seats[seats.IndexOf(empty)] = empty with
            { CustomerIdx = guest.CustomerIdx, CustomerType = guest.CustomerType, CoffeeType = coffee.CoffeeType, StartTime = time };
            var coffees = content.Coffees.ToList();
            if (coffee.Count == 1) coffees.RemoveAt(0);else coffees[0] = coffee with { Count = coffee.Count - 1 };
            CafeFeature.WriteState(player, state, CloneWith(content, seats: seats, coffees: coffees, queue: content.Queue.Skip(1).ToList()));
        }
    }

    private static ulong OfflineRoll(ulong role, long sequence, int day)
    {
        unchecked
        {
            ulong x = role ^ ((ulong)sequence * 0x9E3779B97F4A7C15UL) ^ ((ulong)day << 32);
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return x ^ (x >> 31);
        }
    }
}
