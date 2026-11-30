using System.Security.Cryptography;
using System.Text.Json;

namespace SssjServer.Game.Config;

/// <summary>Validated identity and bounds for real part attributes and affixes, not weapon SKills.</summary>
internal sealed class WeaponPartTable
{
    internal sealed record AttributeRange(uint Type, int Minimum, int Maximum);
    internal sealed record Row(IReadOnlyList<AttributeRange> Attributes, IReadOnlyList<int> NormalPool,
        IReadOnlyList<int> SpecialPool, int MinimumPoint, int MaximumPoint, int SpecialProgressCap,
        IReadOnlyList<int> SpecialProgressIncrements);
    private readonly Dictionary<(uint, uint, uint), Row> _rows = new();
    internal string SourceHash { get; private set; } = "";
    internal int Count => _rows.Count;
    internal Row? Get(Item item) => item.Genre == 4 ? _rows.GetValueOrDefault((item.Detail, item.Particular, item.Level)) : null;

    internal static WeaponPartTable Load(string directory)
    {
        var result = new WeaponPartTable();
        string[] files = { "WeaponParts.txt", "PartsAffix.txt", "FightSkill.txt" };
        if (files.Any(f => !File.Exists(Path.Combine(directory, f)))) return result;
        result.SourceHash = Convert.ToHexString(SHA256.HashData(files.SelectMany(f =>
            SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, f)))).ToArray())).ToLowerInvariant();
        var raw = SettingTable.Load(Path.Combine(directory, files[0]));
        var fights = SettingTable.Load(Path.Combine(directory, files[2]));
        if (raw is null || fights is null) return result;
        var passiveIds = fights.Rows.Where(r => fights.Int(r, "SkillType") == 1)
            .Select(r => fights.Int(r, "SkillId")).ToHashSet();
        var affixes = PartsRefitTable.Load(directory);
        int[] Read(string[] row, string key) => JsonSerializer.Deserialize<int[]>(raw.Str(row, key)) ?? Array.Empty<int>();
        foreach (var cells in raw.Rows)
        {
            try
            {
                if (raw.Int(cells, "Genre") != 4 || raw.Int(cells, "Detail") is < 1 or > 4
                    || raw.Int(cells, "Level") is < 3 or > 4) continue;
                var attributes = Enumerable.Range(1, 3).Select(i => Read(cells, "BaseAttribute" + i)).ToArray();
                if (attributes.Any(a => a.Length != 5 || a[0] is < 1 or > 4 || a[1] > a[2]
                    || (long)a[2] - a[1] + 1 > int.MaxValue)
                    || attributes.Select(a => a[0]).Distinct().Count() != 3) continue;
                var normal = Read(cells, "AffixType"); var special = Read(cells, "SpAffixType");
                var point = Read(cells, "AffixLevel"); var progress = Read(cells, "SpAffixNum");
                if (normal.Length == 0 || special.Length == 0 || normal.Any(i => i <= 0 || i > ushort.MaxValue)
                    || special.Any(i => i <= 1 || i > ushort.MaxValue)
                    || normal.Distinct().Count() != normal.Length || special.Distinct().Count() != special.Length
                    || normal.Intersect(special).Any() || point.Length != 2 || point[0] < 1 || point[1] < point[0]
                    || point[1] > ushort.MaxValue || progress.Length != 5 || progress[0] < 1 || progress.Skip(1).Any(p => p < 0)) continue;
                if (normal.Concat(special).Any(id => affixes.Affix(id) is not { } a
                    || a.Skills.Count == 0 || a.Skills.Any(skill => !passiveIds.Contains(skill)))) continue;
                var row = new Row(Array.AsReadOnly(attributes.Select(a => new AttributeRange((uint)a[0], a[1], a[2])).ToArray()),
                    Array.AsReadOnly(normal), Array.AsReadOnly(special), point[0], point[1], progress[0], Array.AsReadOnly(progress.Skip(1).ToArray()));
                result._rows[((uint)raw.Int(cells, "Detail"), (uint)raw.Int(cells, "Particular"), (uint)raw.Int(cells, "Level"))] = row;
            }
            catch (JsonException) { /* An unknown/malformed template must not produce guessed data. */ }
        }
        return result;
    }
}
