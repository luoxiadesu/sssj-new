using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal sealed class EarlierTowerCardBonus
{
    private sealed record Card((uint, uint, uint, uint) Identity, int Priority, int[] Buffs);
    private readonly List<Card> _cards = new();
    private readonly Dictionary<int, (int Detail, int Type, int Amount)> _buffs = new();
    internal int TokenDetail { get; }
    private readonly int _scoreDetail;

    internal EarlierTowerCardBonus(string settings, int tower)
    {
        TokenDetail = tower switch { 1 => 7, 2 => 16, 3 => 15, 4 => 25, 5 => 29, 6 => 30, 7 => 33, 8 => 35, 9 => 42,
            10 => 46, 11 => 71, 12 => 76, 13 => 90, 14 => 101, _ => 104 };
        _scoreDetail = tower switch { 2 => 17, 3 => 21, 6 => 30, 7 => 34, 11 => 72, _ => 0 };
        var table = SettingTable.Load(Path.Combine(settings, "SmallTowerCardBuff.txt"));
        if (table is not null)
            foreach (var row in table.Rows.Where(row => table.Int(row, "Id") == tower))
            {
                var id = TwentyFirstTowerTable.Numbers(table.Str(row, "GDPL"));
                if (id.Length != 4) continue;
                var buffs = TwentyFirstTowerTable.Numbers(table.Str(row, "MainCardBuffId"))
                    .Concat(TwentyFirstTowerTable.Numbers(table.Str(row, "CommonBuffId"))).ToArray();
                _cards.Add(new(((uint)id[0], (uint)id[1], (uint)id[2], (uint)id[3]), table.Int(row, "Priority"), buffs));
            }
        var data = SettingTable.Load(Path.Combine(settings, "BuffConfig.txt"));
        if (data is not null)
            foreach (var row in data.Rows)
            {
                int type = data.Int(row, "EffectType");
                if (type is not (2 or 3)) continue;
                var values = TwentyFirstTowerTable.Numbers(data.Str(row, "Value1"));
                if (values is [15, var detail, 1, 1, var amount, ..] && (detail == TokenDetail || detail == _scoreDetail))
                    _buffs[data.Int(row, "Id")] = (detail, type, amount);
            }
    }

    internal (int Flat, int Percent, int Score) Snapshot(Player player, int formationId)
    {
        var formation = player.Formations.FirstOrDefault(formation => formation.Id == formationId);
        if (formation is null) return default;
        var identities = formation.Slots.SelectMany(slot => slot.SecondaryCardGuids.Prepend(slot.MainCardGuid))
            .Where(id => id != 0).Select(player.GetItem).OfType<Item>()
            .Select(item => (item.Genre, item.Detail, item.Particular, item.Level)).ToHashSet();
        var chosen = _cards.Where(card => identities.Contains(card.Identity))
            .OrderByDescending(card => card.Priority)
            .ThenBy(card => $"0{card.Identity.Item1}0{card.Identity.Item2}0{card.Identity.Item3}0{card.Identity.Item4}", StringComparer.Ordinal)
            .Take(4).SelectMany(card => card.Buffs).Select(id => _buffs.GetValueOrDefault(id)).ToArray();
        return (chosen.Where(buff => buff.Detail == TokenDetail && buff.Type == 2).Sum(buff => buff.Amount),
            chosen.Where(buff => buff.Detail == TokenDetail && buff.Type == 3).Sum(buff => buff.Amount),
            chosen.Where(buff => _scoreDetail > 0 && buff.Detail == _scoreDetail && buff.Type == 3).Sum(buff => buff.Amount));
    }
}
