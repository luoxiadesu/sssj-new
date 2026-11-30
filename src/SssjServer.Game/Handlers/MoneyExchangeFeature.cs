using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

/// <summary>UI_Exchange: ExChangeMoney -> MoneyBuyMsg; task 1/12 energy, 1/13 gold.</summary>
public sealed class MoneyExchangeFeature : IGameFeature, IGamePulseFeature
{
    internal const string DayKey = "moneyExchangeDay";
    private GameFeatureContext _ctx = null!;
    private readonly Dictionary<(int Type, int Times), (int Cost, int Gain)> _offers = new();
    private readonly Dictionary<int, int> _caps = new();
    internal Func<long> Clock = () => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public string Name => "体力与金币购买（ExChangeMoney）";
    public void Install(GameFeatureContext ctx)
    {
        _ctx = ctx;
        string directory = Path.GetFullPath(ctx.Options.SettingDirectory);
        foreach (var (type, file, gain) in new[] { (1, "EnergyExchange.txt", "Energy"), (2, "GoldExchange.txt", "Gold") })
        {
            var table = SettingTable.Load(Path.Combine(directory, file));
            if (table is null) continue;
            foreach (var row in table.Rows)
            {
                int times = table.Int(row, "Times"), cost = table.Int(row, "Cost"), amount = table.Int(row, gain);
                if (times > 0 && cost > 0 && amount > 0) _offers[(type, times)] = (cost, amount);
            }
        }
        var money = SettingTable.Load(Path.Combine(directory, "MoneyDef.txt"));
        if (money is not null) foreach (var row in money.Rows)
            _caps[money.Int(row, "ID")] = money.Int(row, "MaxValue");
        ctx.MapFunction("ExChangeMoney", Buy);
        ctx.OnPlayerPrepare((_, p) => Refresh(null, p));
    }
    public void OnPlayerPulse(ClientSession session, Player player) => Refresh(session, player);
    private bool NeedsCalendarRefresh(Player p, out long today, out bool known)
    {
        today = GachaFreeDraws.Day(Clock());
        known = long.TryParse(p.Extra.GetValueOrDefault(DayKey)?.ToString(), out long previous);
        return !known || previous < today;
    }

    private static void UpdateCalendar(Player p, long today, bool known)
    {
        if (known)
        {
            p.SetTask(1, 12, 0);
            p.SetTask(1, 13, 0);
        }
        p.Extra[DayKey] = today;
    }

    private void Refresh(ClientSession? session, Player p)
    {
        lock (p)
        {
            if (!NeedsCalendarRefresh(p, out long today, out bool known)) return;
            using var tx = new ActivityMutation(p);
            try
            {
                UpdateCalendar(p, today, known);
                _ctx.Store.SaveRequired(p);
                tx.Commit();
            }
            catch (Exception e) { Log.Warn($"Money exchange calendar not saved: {e.Message}"); return; }
            if (session is not null) PushCounts(session, p);
        }
    }
    private static bool Integer(JsonObject o, string key, out int value)
    {
        value = 0;
        return o[key] is JsonValue v && v.TryGetValue<int>(out value);
    }
    private void Reply(ClientSession session, int error) => _ctx.LuaCalls.CallClientFunction(session,
        "MoneyBuyMsg", new JsonObject { ["nError"] = error, ["nBigBoom"] = 0 });
    private static void PushCounts(ClientSession s, Player p) => GameNotify.PushTaskValues(s,
        new[] { new KeyValuePair<uint,int>(Player.ComposeTaskId(1,12), p.GetTask(1,12)),
                new KeyValuePair<uint,int>(Player.ComposeTaskId(1,13), p.GetTask(1,13)) });
    private Task Buy(ClientSession session, string function, JsonNode? parameter)
    {
        if (session.Tag is not Player p) return Task.CompletedTask;
        if (parameter is not JsonObject o || !Integer(o,"nType",out int type) || type is not (1 or 2)
            || !Integer(o,"nCount",out int count) || count is < 1 or > 20)
        { Reply(session, 20020); return Task.CompletedTask; }
        lock (p)
        {
            int error = 0;
            var changed = new List<int>();
            var birthdayTasks = new List<KeyValuePair<uint, int>>();
            using (var tx = new ActivityMutation(p))
            {
                try
                {
                    if (NeedsCalendarRefresh(p, out long today, out bool known))
                        UpdateCalendar(p, today, known);
                    int task = type == 1 ? 12 : 13, used = p.GetTask(1, task);
                    long cost = 0, gain = 0;
                    if (used < 0 || used > 20) error = 20020;
                    for (int i = 1; error == 0 && i <= count; i++)
                    {
                        if (!_offers.TryGetValue((type, used+i), out var offer)) { error = 20020; break; }
                        cost += offer.Cost; gain += offer.Gain;
                    }
                    // Gold UI includes both free and paid gold in its maximum check.
                    long balance = p.GetMoney(type) + (type == 2 ? (long)p.GetMoney(17) : 0L);
                    if (error == 0 && (!_caps.TryGetValue(type, out int cap) || balance < 0 || balance + gain > cap))
                        error = type == 1 ? 20025 : 20022;
                    int[] pool = ShopFeature.PoolOf(MoneyType.FreeDiamond);
                    long diamonds = pool.Sum(id => (long)p.GetMoney(id));
                    if (error == 0 && (pool.Any(id => p.GetMoney(id) < 0) || diamonds < cost)) error = 20013;
                    if (error == 0)
                    {
                        long left = cost;
                        foreach (int id in pool)
                        {
                            int take = (int)Math.Min(left, p.GetMoney(id));
                            if (take > 0) { p.SetMoney(id,p.GetMoney(id)-take); changed.Add(id); left -= take; }
                        }
                        p.SetMoney(type, checked(p.GetMoney(type) + (int)gain)); changed.Add(type);
                        p.SetTask(1, task, used+count);
                        if (type == 2) BirthdayProgress.Add(_ctx.Missions, p, 17, count, birthdayTasks);
                        BirthdayProgress.Add(_ctx.Missions, p, 149, cost, birthdayTasks);
                        _ctx.Store.SaveRequired(p);
                        tx.Commit();
                    }
                }
                catch (Exception e) { Log.Warn($"Money exchange rolled back: {e.Message}"); error = 20020; }
            }
            if (error == 0)
            {
                GameNotify.PushMoney(session,p,changed);
                GameNotify.PushTaskValues(session, birthdayTasks);
                PushCounts(session,p);
            }
            Reply(session,error);
        }
        return Task.CompletedTask;
    }
}
