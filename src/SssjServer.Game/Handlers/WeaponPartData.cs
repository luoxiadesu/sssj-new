using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

/// <summary>Real AddOriginal representation: attributes plus MiniSkill 7/8/9.</summary>
internal sealed record WeaponPartData(IReadOnlyList<ItemAttr> Attributes, IReadOnlyList<ItemAttr> PendingAttributes,
    IReadOnlyList<WeaponPartAffix> Original, IReadOnlyList<WeaponPartAffix> Pending,
    int Special, int PendingSpecial, int SpecialProgress)
{
    internal (List<ItemAttr> Attributes, List<ItemSkill> Skills) Encode()
    {
        if (Attributes.Count != 3 || PendingAttributes.Count != 3
            || new[] { Attributes, PendingAttributes }.Any(group => group.Any(a => a.AType > 4 || (a.AType == 0 && a.AValue != 0))
                || group.Where(a => a.AType != 0).GroupBy(a => a.AType).Any(g => g.Count() != 1))
            || new[] { Original, Pending }.Any(group => group.Count > 2 || group.Select(a => a.Id).Distinct().Count() != group.Count)
            || Special is < 0 or > ushort.MaxValue || PendingSpecial is < 0 or > ushort.MaxValue || SpecialProgress < 0)
            throw new InvalidDataException("Invalid weapon part fields");
        var attrs = Attributes.Concat(PendingAttributes).Select(a => new ItemAttr { AType = a.AType, AValue = a.AValue }).ToList();
        var skills = Original.Select(a => a.Encode(7)).Concat(Pending.Select(a => a.Encode(8))).ToList();
        // Explicit zeros also clear cached special state on a re-push.
        skills.Add(new() { SkillType = 9, SkillId = (uint)(Special | (PendingSpecial << 16)), SkillLevel = (uint)SpecialProgress });
        return (attrs, skills);
    }

    internal static bool TryDecode(Item item, WeaponPartTable.Row rule, out WeaponPartData? data)
    {
        data = null;
        if (item.Genre != 4 || item.Attrs.Count > 6 || item.Skills.Any(s => s.SkillType is not (7 or 8 or 9))) return false;
        var attrs = item.NormalizedAttrs();
        if (new[] { attrs.Take(3), attrs.Skip(3) }.Any(group =>
            group.Any(a => a.AType > 4 || (a.AType == 0 && a.AValue != 0))
            || group.Where(a => a.AType != 0).GroupBy(a => a.AType).Any(g => g.Count() != 1))) return false;
        bool Read(int type, out WeaponPartAffix[] values)
        {
            var source = item.Skills.Where(s => s.SkillType == type).ToArray();
            values = source.Select(s => new WeaponPartAffix((int)s.SkillId, (int)(s.SkillLevel & 0xffff), (int)(s.SkillLevel >> 16))).ToArray();
            return source.Length <= 2 && source.All(s => s.SkillId <= ushort.MaxValue && rule.NormalPool.Contains((int)s.SkillId))
                && values.Select(v => v.Id).Distinct().Count() == values.Length;
        }
        if (!Read(7, out var original) || !Read(8, out var pending)) return false;
        var special = item.Skills.Where(s => s.SkillType == 9).ToArray();
        if (special.Length > 1) return false;
        uint packed = special.FirstOrDefault()?.SkillId ?? 0, progress = special.FirstOrDefault()?.SkillLevel ?? 0;
        int oldId = (int)(packed & 0xffff), newId = (int)(packed >> 16);
        if ((oldId > 1 && !rule.SpecialPool.Contains(oldId)) || (newId != 0 && !rule.SpecialPool.Contains(newId))
            || progress > rule.SpecialProgressCap) return false;
        data = new(attrs.Take(3).Select(CopyAttribute).ToArray(), attrs.Skip(3).Select(CopyAttribute).ToArray(), original, pending,
            oldId, newId, (int)progress);
        return true;
    }

    private static ItemAttr CopyAttribute(ItemAttr a) => new() { AType = a.AType, AValue = a.AValue };
}

internal sealed record WeaponPartAffix(int Id, int OriginalPoint, int ChargePoint)
{
    internal ItemSkill Encode(int type)
    {
        if (type is not (7 or 8) || Id is < 1 or > ushort.MaxValue
            || OriginalPoint is < 0 or > ushort.MaxValue || ChargePoint is < 0 or > ushort.MaxValue)
            throw new InvalidDataException("Invalid weapon part affix encoding");
        return new() { SkillType = type, SkillId = (uint)Id, SkillLevel = (uint)OriginalPoint | ((uint)ChargePoint << 16) };
    }
}
