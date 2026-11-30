using System.Text.Json;

namespace SssjServer.Game.Config;

public sealed class WeaponCalibrationTable
{
    public sealed record Row(int BaseSkill, IReadOnlyList<int> Fixed, IReadOnlyList<int> Additional)
    {
        // SKills contains firing skills, not a verified calibration pool. Keep the old IDs
        // solely to recognize and resolve previously saved local results without rewriting them.
        // Only an independently validated pool may enable generation. No such resource is loaded.
        public bool CanGenerate { get; internal set; }
    }
    private readonly Dictionary<(uint, uint, uint), Row> _rows = new();
    public Row? Get(Item item) => item.Genre == 2 ? _rows.GetValueOrDefault((item.Detail, item.Particular, item.Level)) : null;
    public static WeaponCalibrationTable Load(string directory)
    {
        var result = new WeaponCalibrationTable();
        var raw = SettingTable.Load(Path.Combine(directory, "Weapon.txt"));
        if (raw is null || !raw.Columns.ContainsKey("SKills")) return result;
        foreach (var row in raw.Rows)
        {
            if (raw.Int(row, "Genre") != 2) continue;
            int[] additional;
            try { additional = JsonSerializer.Deserialize<int[]>(raw.Str(row, "SKills")) ?? Array.Empty<int>(); }
            catch (JsonException) { continue; }
            var fixedIds = new[] { raw.Int(row, "PassiveSkill1"), raw.Int(row, "PassiveSkill2") }.Where(i => i > 0).ToArray();
            if (additional.Length is < 1 or > 2 || additional.Any(i => i <= 0)
                || additional.Distinct().Count() != additional.Length || additional.Intersect(fixedIds).Any()) continue;
            result._rows[((uint)raw.Int(row, "Detail"), (uint)raw.Int(row, "Particular"), (uint)raw.Int(row, "Level"))] =
                new(raw.Int(row, "BaseSkill"), Array.AsReadOnly(fixedIds), Array.AsReadOnly(additional));
        }
        return result;
    }
}
