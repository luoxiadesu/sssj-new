using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

public sealed partial class CafePetFeature
{
    internal string ResetCafePetAssignments(Player player)
    {
        var state = CafePetState.Read(player);
        int previous = state.PetsInCafeCount;
        if (previous == 0) return "咖啡馆目前没有摆放宠物。";
        for (int i = 0; i < state.InCafe.Count; i++) state.InCafe[i] = 0;
        state.Write(player);
        return $"已取消 {previous} 处宠物摆放。重进咖啡馆后可查看。";
    }

    internal string DescribeGmPets(Player player)
    {
        var pets = CafePetState.Read(player).Pets;
        if (pets.Count == 0) return "当前存档没有已领养的宠物。";
        var rows = pets.OrderBy(pet => pet.Uid).Take(20)
            .Select(pet => $"编号 {pet.Uid}，{pet.Name}，{pet.Lv} 级，精力 {pet.Hot}");
        string tail = pets.Count > 20 ? $"\n共 {pets.Count} 只，显示前 20 只。输入 0 可调整全部。" : "";
        return string.Join("\n", rows) + tail;
    }

    internal string GmAddPets(Player player, GmUnlockReport report, int template, int count,
        out IReadOnlyList<CafePet> pets)
    {
        if (!_table.PetTemplates.TryGetValue(template, out var row))
            throw new ArgumentException("没有找到这个宠物模板。");
        if (count is < 1 or > 10) throw new ArgumentException("宠物数量请输入 1 到 10。");
        var state = CafePetState.Read(player);
        if (state.Pets.Count + count > 200 || state.NextUid > int.MaxValue - count)
            throw new ArgumentException("宠物仓位或编号已达上限。");
        long now = Clock();
        var before = new Dictionary<uint, int>(player.Tasks);
        var added = new List<CafePet>(count);
        for (int i = 0; i < count; i++)
        {
            var pet = CreatePet(row, state.NextUid++, now);
            pet.Name = SanitizeName(null, pet.Uid);
            state.Pets.Add(pet);
            added.Add(pet);
            RecordPetAdoption(player, pet, now);
        }
        RefreshPetDerived(player, state, now);
        NoteGmPetTasks(player, report, before);
        state.Write(player);
        pets = added;
        return $"已添加 {count} 只宠物。重进咖啡馆后可查看。";
    }

    internal string GmAdjustPets(Player player, GmUnlockReport report, int uid, int amount, bool energy,
        out IReadOnlyList<CafePet> adjusted)
    {
        int limit = energy ? CafeTable.MaxPetHot : 99999;
        if (amount < 1 || amount > limit)
            throw new ArgumentException($"请输入 1 到 {limit} 的整数。");
        var state = CafePetState.Read(player);
        var pets = state.Pets.Where(pet => uid == 0 || pet.Uid == uid).ToArray();
        if (pets.Length == 0) throw new ArgumentException("没有找到要调整的宠物。");
        foreach (var pet in pets)
        {
            if (energy)
                pet.Hot = (uint)Math.Min(CafeTable.MaxPetHot, pet.Hot + (long)amount);
            else
            {
                if (pet.Exp > int.MaxValue - amount)
                    throw new ArgumentException("宠物现有经验超出可修改范围。");
                var (level, experience) = AddLoveExp(pet, amount);
                pet.Lv = (uint)level;
                pet.Exp = (uint)experience;
            }
        }
        RefreshGmPetProgress(player, state, report, Clock());
        state.Write(player);
        adjusted = pets;
        return $"已更新 {pets.Length} 只宠物的{(energy ? "精力" : "好感经验")}。";
    }

    internal string GmAddPaws(Player player, GmUnlockReport report, int amount)
    {
        if (amount is < 1 or > 9999) throw new ArgumentException("爪印数量请输入 1 到 9999。");
        long now = Clock();
        var meta = RefreshPetWeek(player, now);
        long next = Math.Max(0, ReadInt(meta[BonusPawsKey], 0)) + (long)amount;
        if (next > int.MaxValue) throw new ArgumentException("爪印已达存档上限。");
        meta[BonusPawsKey] = (int)next;
        RefreshGmPetProgress(player, CafePetState.Read(player), report, now);
        return $"已增加 {amount} 个爪印，当前共 {player.GetTask(TaskGroup, 1405)} 个。";
    }

    internal string GmAdjustTour(Player player, GmUnlockReport report, int index, bool reset)
    {
        var area = _tourTable.Area(index) ?? throw new ArgumentException("没有找到这个出游栏位。");
        int status = player.GetTask(PetTourTable.Group, PetTourTable.TaskStateOff + index);
        if (reset)
        {
            if (status == PetTourTable.StateLocked) throw new ArgumentException("这个出游栏位尚未解锁。");
            var before = new Dictionary<uint, int>(player.Tasks);
            ResetTourSlot(player, area);
            NoteGmPetTasks(player, report, before);
            return "已重置这个出游栏位。重新打开宠物出游界面可查看。";
        }

        if (status != PetTourTable.StateRunning) throw new ArgumentException("这个栏位没有进行中的出游。");
        if (_tourTable.Tour(player.GetTask(PetTourTable.Group, PetTourTable.TaskTourIdOff + index)) is null)
            throw new ArgumentException("这次出游缺少有效的路线配置。");
        int timeKey = PetTourTable.TaskTimeOff + index;
        int started = player.GetTask(PetTourTable.Group, timeKey);
        long target = Clock() - CafePetBuffEffects.TourSeconds(player, _ctx.Options.SettingDirectory, area.Hour);
        if (started <= 0 || target is <= 0 or > int.MaxValue) throw new ArgumentException("出游计时数据无效。");
        if (started > target)
        {
            player.SetTask(PetTourTable.Group, timeKey, (int)target);
            report.NoteTask(Player.ComposeTaskId(PetTourTable.Group, timeKey), (int)target);
        }
        return "出游计时已结束。返回宠物出游界面查看结果并领取奖励。";
    }

    private void RefreshGmPetProgress(Player player, CafePetState state, GmUnlockReport report, long now)
    {
        var before = new Dictionary<uint, int>(player.Tasks);
        RefreshPetDerived(player, state, now);
        NoteGmPetTasks(player, report, before);
    }

    private static void NoteGmPetTasks(Player player, GmUnlockReport report, Dictionary<uint, int> before)
    {
        foreach (var pair in player.Tasks)
            if (before.GetValueOrDefault(pair.Key) != pair.Value) report.NoteTask(pair.Key, pair.Value);
    }
}
