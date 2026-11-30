using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

/// <summary>Grant configured collection ownership once to the built-in phone test account.</summary>
internal sealed class PhoneCollectionUnlock
{
    internal const string Marker = "phoneCollections20261104";
    private readonly HouseTable _house;
    private readonly int[] _outdoors;
    private readonly (int Group, int Id, int? Duration)[] _cosmetics;
    private readonly int[] _themes, _backgrounds, _encyclopedia;

    internal PhoneCollectionUnlock(string directory)
    {
        _house = HouseTable.Load(directory);
        _outdoors = _house.Items.Values.Where(row => !row.IsSystem && row.Type == _house.OutDoorScene)
            .Select(row => row.Id).Order().ToArray();
        _cosmetics = new[] { ("HeadFrame.txt", 11), ("Skin.txt", 76), ("Board.txt", 77), ("Babble.txt", 78) }
            .SelectMany(spec => Read(directory, spec.Item1, "ID", (table, row) =>
                (spec.Item2, table.Int(row, "ID"),
                 table.Int(row, "Type") == 1 ? (int?)null : table.Int(row, "LimitTime"))))
            .Where(entry => entry.Item2 > 0).ToArray();
        _themes = ReadIds(directory, "MainOrnament.txt", "id");
        _backgrounds = ReadIds(directory, "MainSkinBg.txt", "id");
        _encyclopedia = ReadIds(directory, "Riki.txt", "Id");
    }

    private static T[] Read<T>(string directory, string file, string column, Func<SettingTable, string[], T> read)
    {
        var table = SettingTable.LoadAuto(Path.Combine(directory, file), column)
            ?? throw new InvalidDataException($"手机收藏配置缺失：{file}");
        return table.Rows.Select(row => read(table, row)).ToArray();
    }

    private static int[] ReadIds(string directory, string file, string column) =>
        Read(directory, file, column, (table, row) => table.Int(row, column))
            .Where(id => id > 0).Distinct().ToArray();

    internal bool Apply(Player player, int now, Action<Player> save)
    {
        if (player.Account != "offline-test" || player.Extra.ContainsKey(Marker))
            return false;

        using var mutation = new ActivityMutation(player);
        foreach (var (group, id, duration) in _cosmetics)
        {
            int value = player.GetTask(group, id);
            if (duration is null ? value == 0 : (long)value + duration.Value <= now)
                player.SetTask(group, id, now);
        }
        foreach (int id in _themes)
        {
            if (player.GetTask(87, id) <= 0) player.SetTask(87, id, now);
            uint key = Player.ComposeTaskId(87, id + 20000);
            if (!player.Tasks.TryGetValue(key, out int value) || value < 0) player.Tasks[key] = 1;
        }
        foreach (int id in _backgrounds)
            if (player.GetTask(87, id + 2000) <= 0) player.SetTask(87, id + 2000, 1);
        foreach (int id in _encyclopedia)
            if (player.GetTask(53, id) <= 0) player.SetTask(53, id, 1);

        var house = HouseFeature.ReadOrCreate(player, _house);
        var items = house.Furniture.ToList();
        var owned = items.Select(item => item.TemplateId).ToHashSet();
        uint next = house.NextObjId;
        foreach (int id in _outdoors)
            if (owned.Add(id))
            {
                items.Add(new HouseFurniture(next, id, 0, 0, 0, 0, 0, 0, 0));
                next = checked(next + 1);
            }
        HouseFeature.WriteState(player, new HouseState { Furniture = items, NextObjId = next });
        player.Extra[Marker] = 1;
        save(player);
        mutation.Commit();
        return true;
    }
}
