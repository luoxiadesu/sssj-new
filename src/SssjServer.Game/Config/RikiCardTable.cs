using SssjServer.Game.Handlers;

namespace SssjServer.Game.Config;

/// <summary>Riki.lua uses dedicated 1112/1114 messages, independently of card ownership group 7.</summary>
public sealed class RikiCardTable
{
    private readonly Dictionary<(uint G, uint D, uint P, uint L), List<uint>> _cards = new();
    private readonly Dictionary<(uint G, uint D, uint P, uint L), List<uint>> _items = new();
    private readonly HashSet<uint> _freeStories = new();
    internal bool CanClaimStory(int id) => id > 0 && _freeStories.Contains((uint)id);
    private readonly HashSet<uint> _ids = new();
    public static RikiCardTable Load(string directory)
    {
        var result = new RikiCardTable();
        var table = SettingTable.Load(Path.Combine(directory, "Riki.txt"));
        if (table is null) return result;
        foreach (var row in table.Rows)
        {
            int id = table.Int(row, "Id");
            if (id <= 0 || id > ushort.MaxValue) continue;
            result._ids.Add((uint)id);
            int type = table.Int(row, "Type"), g = table.Int(row, "G");
            int d = table.Int(row, "D"), p = table.Int(row, "P"), l = table.Int(row, "L");
            if (type == 6 && d != 0 && p > 0 && l > 0 && table.Int(row, "RatdisNum") > 0
                && FreeUnlockSources.Stories.Contains(id)) result._freeStories.Add((uint)id);
            var index = type switch
            {
                1 or 4 when g == 1 => result._cards,
                2 when g == 2 => result._items,
                3 or 8 when g is 16 or 17 => result._items,
                _ => null,
            };
            if (index is null || d <= 0 || p <= 0 || l <= 0) continue;
            var key = ((uint)g, (uint)d, (uint)p, (uint)l);
            if (!index.TryGetValue(key, out var ids)) index[key] = ids = new();
            if (!ids.Contains((uint)id)) ids.Add((uint)id);
        }
        return result;
    }

    internal IReadOnlyList<uint> MarkOwned(Player player, uint g, uint d, uint p, uint l)
    {
        var changed = new List<uint>();
        if (!(g == 1 ? _cards : _items).TryGetValue((g, d, p, l), out var ids)) return changed;
        foreach (uint id in ids)
        {
            if (player.GetTask(53, (int)id) > 0) continue;
            player.SetTask(53, (int)id, 1);
            changed.Add(id);
        }
        return changed;
    }

    internal bool SyncOwned(Player player, CharacterCardTable templates)
    {
        bool changed = false;
        foreach (var key in _cards.Keys)
            if (templates.Get(key.G, key.D, key.P, key.L) is not null
                && CardCollection.HasOwned(player, key.G, key.D, key.P, key.L))
                changed |= MarkOwned(player, key.G, key.D, key.P, key.L).Count > 0;
        foreach (var item in player.Items)
            if (item.Genre != 1 && item.Count > 0)
                changed |= MarkOwned(player, item.Genre, item.Detail, item.Particular, item.Level).Count > 0;
        return changed;
    }

    internal IEnumerable<uint> OwnedIds(Player player)
        => _ids.Where(id => player.GetTask(53, (int)id) > 0).Order();
}
