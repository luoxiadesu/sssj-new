using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal static class WeaponCalibration
{
    internal const int MaterialCost = 3, GoldCost = 2500;

    // Existing local results remain recognizable for retries/selection. Generation additionally
    // requires an independently validated pool; template firing SKills are not such a pool.
    internal static List<ItemSkill>? Baseline(Item item, WeaponCalibrationTable.Row row)
    {
        var old = item.Skills.Where(s => s.SkillType == 2).ToArray();
        if (old.Length > row.Fixed.Count + 2) return null;
        for (int i = 0; i < Math.Min(old.Length, row.Fixed.Count); i++)
            if (old[i].SkillId != (uint)row.Fixed[i] || old[i].SkillLevel == 0) return null;
        if (old.Length > row.Fixed.Count && (old.Length != row.Fixed.Count + row.Additional.Count
            || old.Skip(row.Fixed.Count).Where((s, i) => s.SkillId != (uint)row.Additional[i] || s.SkillLevel is < 1 or > 10).Any())) return null;
        if (old.Length == row.Fixed.Count + row.Additional.Count
            || (!row.CanGenerate && old.Length == row.Fixed.Count)) return item.Skills;
        // Incomplete existing random/pending data is not silently overwritten.
        if (item.Skills.Any(s => s.SkillType == 4)) return null;
        var next = item.Skills.Where(s => s.SkillType != 2).ToList();
        if (!next.Any(s => s.SkillType == 1) && row.BaseSkill > 0)
            next.Add(new() { SkillType = 1, SkillId = (uint)row.BaseSkill, SkillLevel = 1 });
        for (int i = 0; i < row.Fixed.Count; i++) next.Add(i < old.Length ? old[i]
            : new() { SkillType = 2, SkillId = (uint)row.Fixed[i], SkillLevel = 1 });
        if (row.CanGenerate)
            foreach (int id in row.Additional) next.Add(new() { SkillType = 2, SkillId = (uint)id, SkillLevel = 1 });
        return next;
    }

    internal static bool ValidPending(Item item, WeaponCalibrationTable.Row row)
    {
        var pending = item.Skills.Where(s => s.SkillType == 4).ToArray();
        return pending.Length == row.Additional.Count && pending.Where((s, i) =>
            s.SkillId != (uint)row.Additional[i] || s.SkillLevel is < 1 or > 10).Any() == false;
    }
}

public sealed partial class WeaponFeature
{
    private WeaponCalibrationTable _calibration = null!;
    internal Func<int, int> CalibrationDraw { get; set; } = max => Random.Shared.Next(max);

    private void PrepareWeaponSkills(ClientSession session, Player player)
    {
        lock (player)
        {
            var changed = new List<(Item Item, List<ItemSkill> Old)>();
            foreach (var item in player.Items.Where(i => i.Genre == 2 && i.Count == 1))
            {
                var row = _calibration.Get(item); if (row is null) continue;
                var next = WeaponCalibration.Baseline(item, row);
                if (next is null || ReferenceEquals(next, item.Skills)) continue;
                changed.Add((item, item.Skills)); item.Skills = next;
            }
            if (changed.Count == 0) return;
            try { _ctx.Store.SaveRequired(player); }
            catch (Exception e)
            {
                foreach (var pair in changed) pair.Item.Skills = pair.Old;
                Log.Warn($"Weapon skill defaults rolled back: {e.Message}");
            }
        }
    }

    private static bool CalibrationGuid(JsonObject? param, out uint guid)
    {
        guid = 0;
        return param?["nGuid"] is JsonValue v && v.TryGetValue<uint>(out guid) && guid > 0;
    }

    private Task Calibrate(ClientSession session, Player player, JsonObject? param)
    {
        if(LocalCalibrationRequest(param))return LocalCalibration(session,player,param!,false);
        if (!CalibrationGuid(param, out uint guid)) return CalibrationFailure(session, CmdRecast);
        var target = FindWeapon(player, guid); var row = target is null ? null : _calibration.Get(target);
        if (target is null || target.Count != 1 || row is null) return CalibrationFailure(session, CmdRecast);
        var baseline = WeaponCalibration.Baseline(target, row);
        if (baseline is null) return CalibrationFailure(session, CmdRecast);
        if (target.Skills.Any(s => s.SkillType == 4))
        {
            if (!WeaponCalibration.ValidPending(target, row)) return CalibrationFailure(session, CmdRecast);
            GameNotify.PushItem(session, target); Ok(session, CmdRecast); return Task.CompletedTask;
        }
        // A successful transaction cannot make an unverified firing-skill reroll meaningful.
        // Reject before drawing, charging, saving or publishing a changed inventory.
        if (!row.CanGenerate) return CalibrationFailure(session, CmdRecast);
        var materials = player.Items.Where(i => i.Genre == 7 && i.Detail == 8 && i.Particular == 1 && i.Level == 4
            && i.Count > 0 && i.LockOn == 0 && i.OwnGuid == 0).OrderBy(i => i.Guid).ToArray();
        if (player.GetMoney(2) < WeaponCalibration.GoldCost || materials.Sum(i => (long)i.Count) < WeaponCalibration.MaterialCost
            || materials.Select(i => i.Guid).Distinct().Count() != materials.Length) return CalibrationFailure(session, CmdRecast);
        var next = baseline.ToList();
        foreach (int id in row.Additional)
        {
            int roll = CalibrationDraw(10); if (roll is < 0 or >= 10) return CalibrationFailure(session, CmdRecast);
            next.Add(new() { SkillType = 4, SkillId = (uint)id, SkillLevel = (uint)(roll + 1) });
        }
        var oldSkills = target.Skills; var oldItems = player.Items.ToArray();
        var counts = materials.Select(i => (Item: i, Count: i.Count)).ToArray();
        int gold = player.GetMoney(2), remaining = WeaponCalibration.MaterialCost;
        foreach (var item in materials)
        {
            int take = (int)Math.Min((uint)remaining, item.Count); item.Count -= (uint)take; remaining -= take;
            if (item.Count == 0) player.Items.Remove(item);
            if (remaining == 0) break;
        }
        player.SetMoney(2, gold - WeaponCalibration.GoldCost); target.Skills = next;
        try { _ctx.Store.SaveRequired(player); }
        catch (Exception e)
        {
            target.Skills = oldSkills; player.Items.Clear(); player.Items.AddRange(oldItems);
            foreach (var pair in counts) pair.Item.Count = pair.Count;
            player.SetMoney(2, gold); Log.Warn($"Weapon calibration rolled back: {e.Message}");
            return CalibrationFailure(session, CmdRecast);
        }
        GameNotify.PushMoney(session, player, 2);
        GameNotify.PushItemsRemoved(session, materials.Where(i => i.Count == 0).ToArray());
        foreach (var item in materials.Where(i => i.Count > 0 && counts.Any(p => p.Item == i && p.Count != i.Count))) GameNotify.PushItem(session, item);
        GameNotify.PushItem(session, target); Ok(session, CmdRecast);
        return Task.CompletedTask;
    }

    private Task ChooseCalibration(ClientSession session, Player player, JsonObject? param)
    {
        if(LocalCalibrationRequest(param))return LocalCalibration(session,player,param!,true);
        if (!CalibrationGuid(param, out uint guid) || param?["nSelect"] is not JsonValue selectValue
            || !selectValue.TryGetValue<int>(out int select) || select is not (RecastKeepOld or RecastTakeNew))
            return CalibrationFailure(session, CmdRecastChoose);
        var target = FindWeapon(player, guid); var row = target is null ? null : _calibration.Get(target);
        if (target is null || target.Count != 1 || row is null || WeaponCalibration.Baseline(target, row) is null)
            return CalibrationFailure(session, CmdRecastChoose);
        if (!target.Skills.Any(s => s.SkillType == 4))
        { GameNotify.PushItem(session, target); Ok(session, CmdRecastChoose); return Task.CompletedTask; }
        if (!WeaponCalibration.ValidPending(target, row)) return CalibrationFailure(session, CmdRecastChoose);
        var old = target.Skills;
        var next = old.Where(s => s.SkillType != 4).ToList();
        if (select == RecastTakeNew)
        {
            var fixedSkills = next.Where(s => s.SkillType == 2).Take(row.Fixed.Count).ToArray();
            next.RemoveAll(s => s.SkillType == 2); next.AddRange(fixedSkills);
            next.AddRange(old.Where(s => s.SkillType == 4).Select(s => new ItemSkill { SkillType = 2, SkillId = s.SkillId, SkillLevel = s.SkillLevel }));
        }
        target.Skills = next;
        try { _ctx.Store.SaveRequired(player); }
        catch (Exception e)
        { target.Skills = old; Log.Warn($"Weapon calibration choice rolled back: {e.Message}"); return CalibrationFailure(session, CmdRecastChoose); }
        GameNotify.PushItem(session, target); Ok(session, CmdRecastChoose); return Task.CompletedTask;
    }

    private Task CalibrationFailure(ClientSession session, int command)
    { Fail(session, command, ErrGeneric); return Task.CompletedTask; }
}
