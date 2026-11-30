using System.Text.Json;

namespace SssjServer.Game.Config;

/// <summary>Serialized FightSkill configuration exported as full TSV, not the legacy SkillConfig file names.</summary>
public sealed class FightSkillTable
{
    private readonly Dictionary<int, FightSkillTemplate> _skills = new();
    public int Count => _skills.Count;
    public IEnumerable<FightSkillTemplate> All => _skills.Values;
    public FightSkillTemplate? Get(int id) => _skills.GetValueOrDefault(id);

    public static FightSkillTable Load(string directory)
    {
        var raw = SettingTable.Load(Path.Combine(directory, "FightSkill.txt"))
            ?? throw new InvalidDataException("FightSkill configuration is required");
        if (new[] { "SkillId", "CD", "UseCount" }.Any(k => !raw.Columns.ContainsKey(k)))
            throw new InvalidDataException("FightSkill resource columns are missing");
        var result = new FightSkillTable();
        foreach (var row in raw.Rows)
        {
            if (!int.TryParse(raw.Str(row, "SkillId"), out int id) || id <= 0
                || !int.TryParse(raw.Str(row, "UseCount"), out int count))
                throw new InvalidDataException("Invalid skill resource identity/count");
            int[] curve;
            try { curve = JsonSerializer.Deserialize<int[]>(raw.Str(row, "CD")) ?? throw new JsonException(); }
            catch (JsonException e) { throw new InvalidDataException("Invalid cooldown curve", e); }
            if (!result._skills.TryAdd(id, new(id, curve, Math.Max(1, count))))
                throw new InvalidDataException("Duplicate FightSkill ID");
        }
        if (result.Count == 0) throw new InvalidDataException("Empty skill configuration");
        return result;
    }
}

public sealed class FightSkillTemplate
{
    private readonly int[] _cooldown;
    public int SkillId { get; }
    public int MaximumCharges { get; }
    internal FightSkillTemplate(int id, int[] cooldown, int charges)
    {
        // Defensive policy: actual 8975 curves are empty, constant or strictly ordered pairs.
        if (cooldown.Length > 1 && (cooldown.Length % 2 != 0 || cooldown.Where((_, i) => i % 2 == 0).Any(v => v <= 0)
            || Enumerable.Range(1, cooldown.Length / 2 - 1).Any(i => cooldown[2*i] <= cooldown[2*i-2])))
            throw new InvalidDataException("Unordered or incomplete skill level curve");
        SkillId = id; _cooldown = cooldown.ToArray(); MaximumCharges = charges;
    }

    /// <summary>Original int-array overload: interpolate/extrapolate in double, truncate toward zero.</summary>
    public int CooldownUnits(int level)
    {
        if (level < 1 || _cooldown.Length == 0) return 0;
        if (_cooldown.Length == 1) return _cooldown[0];
        double previousLevel = 0, previousValue = 0;
        for (int i = 0; i < _cooldown.Length; i += 2)
        {
            double currentLevel = _cooldown[i], currentValue = _cooldown[i+1];
            if (level == currentLevel) return _cooldown[i+1];
            if (level < currentLevel || i == _cooldown.Length - 2)
            {
                double value = currentValue == previousValue ? previousValue
                    : previousValue + (currentValue - previousValue) * (level - previousLevel) / (currentLevel - previousLevel);
                // ARM64 FCVTZS saturation; NaN cannot arise from validated curves.
                return value >= int.MaxValue ? int.MaxValue : value <= int.MinValue ? int.MinValue : (int)value;
            }
            previousLevel = currentLevel; previousValue = currentValue;
        }
        throw new InvalidOperationException();
    }

    // Native SchoolTools.Int2Time multiplies by float32 at decoded constant 0x3abf230.
    public float BaseCooldownSeconds(int level) => CooldownUnits(level) * 0.05f;
}
