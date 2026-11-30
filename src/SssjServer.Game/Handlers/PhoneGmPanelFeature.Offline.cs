using System.Text.Json.Nodes;
using SssjServer.Game.Config;
using SssjServer.Core;

namespace SssjServer.Game.Handlers;

public sealed partial class PhoneGmPanelFeature
{
    private HouseTable _house = null!;
    private GirlMoodRecovery _gmMood = null!;
    private Dictionary<int, ItemTemplate> _furnitureItems = null!;
    private BountyTable _bounties = null!;
    private ChallengeTable _challenge = null!;
    private TwentyFirstTowerTable _tower21 = null!;
    private SignUpTable _sign = null!;
    private WeaponGachaTable _weaponGacha = null!;
    private MercenaryTable _mercenary = null!;

    private void InstallOfflineActions(string directory)
    {
        _house = HouseTable.Load(directory);
        _gmMood = new GirlMoodRecovery(directory);
        _furnitureItems = _context.ItemTemplates.All.Where(item => item.ClassName == "CafeItemAuto")
            .Select(item => (Item: item, Id: int.TryParse(item.ExtParam1, out int id) ? id : 0))
            .Where(entry => entry.Id > 0).GroupBy(entry => entry.Id)
            .ToDictionary(group => group.Key, group => group.First().Item);
        _bounties = BountyTable.Load(directory);
        _challenge = ChallengeTable.Load(directory);
        _tower21 = TwentyFirstTowerTable.Load(directory);
        _sign = SignUpTable.Load(directory);
        _weaponGacha = WeaponGachaTable.Load(directory);
        _mercenary = MercenaryTable.Load(directory);
    }

    private string RaiseFormation(Player player, GmUnlockReport report, int formationId, int kind, int level)
    {
        if (kind is < 0 or > 3) throw new ArgumentException("请填写有效的养成类型。");
        var ids = FormationItems(player, formationId);
        string[] equipment = ["普通角色卡", "武器", "模块"];
        var messages = new List<string>();
        for (uint genre = 1; genre <= equipment.Length; genre++)
        {
            if (kind != 0 && kind != genre) continue;
            var changes = new GmUnlockReport();
            messages.Add(RaiseEquipment(player, changes, genre, level, equipment[genre - 1], ids));
            report.Merge(changes);
        }
        return string.Join("\n", messages);
    }

    private static HashSet<uint> FormationItems(Player player, int formationId)
    {
        if (formationId <= 0 || player.Formations.FirstOrDefault(formation => formation.Id == (uint)formationId) is not { } formation)
            throw new ArgumentException("没有找到这个编队编号。");
        var ids = new HashSet<uint>();
        foreach (var slot in formation.Slots)
        {
            ids.Add(slot.MainCardGuid);
            ids.Add(slot.UsedCardGuid);
            ids.Add(slot.WeaponGuid);
            ids.UnionWith(slot.SecondaryCardGuids);
            ids.UnionWith(slot.RuneItems);
        }
        ids.Remove(0);
        if (ids.Count == 0) throw new ArgumentException("这个编队还没有上阵角色卡或装备。");

        return ids;
    }

    private static string SendTestMail(Player player, out MailEntry mail)
    {
        return SaveTestMail(player, "单机邮件测试", "收到这封邮件表示当前存档的邮件收取流程正常。", null, out mail);
    }

    private static string SaveTestMail(Player player, string title, string body, IEnumerable<int[]>? items, out MailEntry mail)
    {
        var existing = MailFeature.Load(player);
        if (existing.Count >= 200 || existing.Any(message => message.Id == int.MaxValue))
            throw new ArgumentException("邮箱空间或邮件编号已达上限。");
        mail = MailFeature.AddMail(player, title, "单机调试", body, items);
        return "测试邮件已保存到当前存档的邮箱。";
    }

    private string ClearConsumables(Player player, GmUnlockReport report)
    {
        // Only normal consumables and gifts, with lock and template checks.
        var items = player.Items.Where(item => item.Genre is 5 or 10 or 22 && item.Count > 0 &&
            _context.ItemTemplates.Get(item.Genre, item.Detail, item.Particular, item.Level) is { AutoUse: false } &&
            BagFeature.CheckSellable(player, item) == 0).ToArray();
        foreach (var item in items)
        {
            player.Items.Remove(item);
            report.NoteRemoved(item);
        }
        return $"已清除 {items.Length} 组未锁定的普通消耗品及礼物。";
    }

    private string ResetMercenaryAttempts(Player player, GmUnlockReport report)
    {
        int week = _mercenary.CurrentWeekId(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (week <= 0 || _mercenary.WeekCount <= 0)
            throw new ArgumentException("当前没有开放的单机佣兵塔。");
        if (player.GetTask(MercenaryTable.Group, MercenaryTable.TaskCurWeekId) != week)
            throw new ArgumentException("请先进入本周佣兵塔界面，再恢复次数。");
        WriteTask(player, report, MercenaryTable.Group, MercenaryTable.TaskWeekCount, _mercenary.WeekCount);
        return $"佣兵塔本周剩余次数已恢复为 {_mercenary.WeekCount} 次，当前战局保留。";
    }

    private CafePetFeature PetSystem() => _context.CafePets ?? throw new ArgumentException("当前版本缺少宠物配置。");

    private string AddFurniture(Player player, int id, int count, out RewardGrantResult reward)
    {
        if (count is < 1 or > 99) throw new ArgumentException("家具数量请输入 1 到 99。");
        if (!_furnitureItems.TryGetValue(id, out var entry)
            || !_context.Rewards.CanReceiveFurniture(player, entry.G, entry.D, entry.P, entry.L, count))
            throw new ArgumentException("家具编号无效，或库存已达上限。");
        reward = _context.Rewards.Grant(player, [[(int)entry.G, (int)entry.D, (int)entry.P, (int)entry.L, count]], RewardSource.Extra);
        if (reward.ChangedFurniture.Count != count) throw new InvalidOperationException("Furniture grant did not match request.");
        UpdateFurnitureComfort(player);
        return $"已向仓库发放 {count} 件家具。重进咖啡馆后可查看。";
    }

    private string AdjustStoredFurniture(Player player, GmUnlockReport report, bool sell)
    {
        var state = HouseFeature.ReadOrCreate(player, _house);
        var targets = state.Furniture.Where(item => item.ObjId >= HouseTable.MinPlayerObjId &&
            item.RoomId == 0 && item.ParentId == 0 &&
            (!sell || _cafe.Furniture.TryGetValue(item.TemplateId, out var row) && row.SellPrice > 0)).ToArray();
        if (targets.Length == 0) return "仓库中没有符合条件的未摆放家具。";
        if (sell)
        {
            long price = targets.Sum(item => (long)_cafe.Furniture[item.TemplateId].SellPrice);
            long balance = player.GetMoney(MoneyType.Gold) + price;
            if (balance > _moneyCaps.GetValueOrDefault(MoneyType.Gold))
                throw new ArgumentException("出售后金币会超过余额上限，请先降低金币余额。");
            player.SetMoney(MoneyType.Gold, (int)balance);
            report.NoteMoney(MoneyType.Gold);
        }

        var ids = targets.Select(item => item.ObjId).ToHashSet();
        state.Furniture.RemoveAll(item => ids.Contains(item.ObjId));
        HouseFeature.WriteState(player, state);
        UpdateFurnitureComfort(player);
        return $"已{(sell ? "出售" : "删除")} {targets.Length} 件仓库家具。重进咖啡馆后可查看。";
    }

    private void UpdateFurnitureComfort(Player player)
    {
        var cafe = CafeFeature.ReadState(player, _cafe);
        int score = HouseComfort.Calculate(_house, HouseFeature.ReadOrCreate(player, _house), cafe.Level, _cafe.MaxComfort);
        if (score == cafe.Comfort) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _gmMood.Refresh(null, player, now, notify: false);
        CafeFeature.WriteState(player, cafe with { Comfort = score });
        _gmMood.Refresh(null, player, now, notify: false);
    }

    private string UnlockBounties(Player player, GmUnlockReport report)
    {
        var groups = _bounties.All.GroupBy(level => level.Id).ToArray();
        if (groups.Length == 0) throw new ArgumentException("没有找到单机悬赏关卡配置。");
        foreach (var group in groups)
        {
            int key = 100 + group.Key;
            int value = Math.Max(player.GetTask(9, key), group.Max(level => level.Diff) - 1);
            WriteTask(player, report, 9, key, value);
        }
        return "已解锁单机悬赏的已配置难度。重新打开悬赏界面可查看。";
    }

    private string ResetBountyRewards(Player player, GmUnlockReport report)
    {
        var groups = _bounties.All.GroupBy(level => level.EventType).ToArray();
        if (groups.Length == 0) throw new ArgumentException("没有找到单机悬赏奖励配置。");
        foreach (var group in groups)
            WriteTask(player, report, 9, 4000 + group.Key, group.Select(level => level.DailyLimit).Distinct().Single());
        long day = BountyDaily.Day(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        long.TryParse(player.Extra.GetValueOrDefault(BountyDaily.DayKey)?.ToString(), out long old);
        player.Extra[BountyDaily.DayKey] = JsonValue.Create(Math.Max(old, day));
        return "悬赏的每日奖励次数已恢复到配置上限。";
    }

    private string ResetChallengeAttempts(Player player, GmUnlockReport report)
    {
        if (_challenge.WeekCount == 0) throw new ArgumentException("没有找到挑战塔赛期配置。");
        long day = ChallengeDaily.Day(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        long.TryParse(player.Extra.GetValueOrDefault(ChallengeDaily.DayKey)?.ToString(), out long old);
        player.Extra[ChallengeDaily.DayKey] = JsonValue.Create(Math.Max(old, day));
        WriteTask(player, report, ChallengeTable.Group, ChallengeDaily.RemainingTask, _challenge.AttackTimes);
        return $"挑战塔次数已恢复到 {_challenge.AttackTimes} 次。";
    }

    private string MarkTower21(Player player, GmUnlockReport report, int id)
    {
        if (!_tower21.Levels.TryGetValue(id, out var level)) throw new ArgumentException("没有找到第 21 期的这个关卡。");
        foreach (int prior in level.Previous.Where(prior => prior > 0))
            if (player.GetTask(TwentyFirstTowerHandler.Group, TwentyFirstTowerHandler.ProgressBase + prior) <= 0)
                throw new ArgumentException($"请先通关前置关卡 {prior}。");
        int key = TwentyFirstTowerHandler.ProgressBase + id;
        if (player.GetTask(TwentyFirstTowerHandler.Group, key) <= 0)
            WriteTask(player, report, TwentyFirstTowerHandler.Group, key, 1);
        return $"「电子世界大冒险」关卡 {id} 通关状态已保存。请重新打开活动塔。";
    }

    private string SetSignDays(Player player, GmUnlockReport report, int count)
    {
        var now = DateTimeOffset.UtcNow;
        var (month, day) = SignUpFeature.SignDay(now);
        int max = _sign.MaxCount(month);
        if (max <= 0) throw new ArgumentException("没有找到本月签到配置。");
        var sign = new SignUpFeature { Clock = () => now };
        foreach (var change in sign.ResetIfNeeded(player)) report.NoteTask(change.Key, change.Value);
        bool signedToday = player.GetTask(SignUpFeature.TaskGroup, SignUpFeature.TaskTodaySigned) > 0;
        max = Math.Min(max, signedToday ? day : day - 1);
        if (count < (signedToday ? 1 : 0) || count > max)
            throw new ArgumentException($"按当前签到状态，累计天数可设为 {(signedToday ? 1 : 0)} 到 {max}。");
        WriteTask(player, report, SignUpFeature.TaskGroup, SignUpFeature.TaskMonthCount, count);
        return $"本月累计签到天数已设为 {count}。重新打开签到页后可查看。";
    }

    private string SetWeaponCustomTimes(Player player, GmUnlockReport report, int poolId, int count)
    {
        if (poolId is <= 0 or > 0xFFFF - WeaponForgeFeature.TaskWeaponCustomTime ||
            _weaponGacha.Get(poolId, DateTimeOffset.UtcNow.ToUnixTimeSeconds()) is not { JudgeType: 1, SetUpNum: > 0 } pool)
            throw new ArgumentException("没有找到支持自选的武器补给池。");
        if (count < 0 || count > pool.SetUpNum)
            throw new ArgumentException($"已使用次数请输入 0 到 {pool.SetUpNum}。");
        WriteTask(player, report, WeaponForgeFeature.TaskGroup, WeaponForgeFeature.TaskWeaponCustomTime + poolId, count);
        return $"武器补给自选次数已设为已使用 {count} 次，剩余 {pool.SetUpNum - count} 次。";
    }

    private static uint ReadCardGuid(JsonObject request)
        => request["card"] is JsonValue value && value.TryGetValue<uint>(out uint guid) ? guid : 0;

    private (Item Card, CardRefitRow Row) ReadRefittableCard(Player player, uint guid)
    {
        if (guid == 0 || player.GetItem(guid) is not { Genre: CardFeature.CardGenre, Count: > 0 } card ||
            _cards.RefitOf((int)card.Genre, (int)card.Detail, (int)card.Particular, (int)card.Level) is not { MaxRefit: > 0 } row)
            throw new ArgumentException("没有找到支持改造的角色卡。");
        return (card, row);
    }

    private string SetCardSync(Player player, GmUnlockReport report, uint guid, int value)
    {
        var (card, row) = ReadRefittableCard(player, guid);
        int cap = row.Steps.Max(step => step.NeedSync);
        if (value < 0 || value > cap) throw new ArgumentException($"这张卡的同调值请输入 0 到 {cap}。");
        card.SyncRate = (uint)value;
        report.NoteItem(card);
        return $"角色卡同调值已设为 {value}。重新打开角色卡详情可查看。";
    }

    private string SetCardRefits(Player player, GmUnlockReport report, uint guid, int value)
    {
        var (card, row) = ReadRefittableCard(player, guid);
        if (value < 0 || value > row.MaxRefit)
            throw new ArgumentException($"这张卡的改造次数请输入 0 到 {row.MaxRefit}。");
        if (card.RefitNum == value) return $"这张卡的改造次数已是 {value}。";
        card.RefitNum = (uint)value;
        if (CardRefitCollection.Mark(player, card, _cards, _context.CharacterCards) is { } change)
            report.NoteTask(change.Key, change.Value);
        report.NoteItem(card);
        return $"角色卡改造次数已设为 {value}。重新打开角色卡详情可查看。";
    }

    private string FinishCardRefitMission(Player player, GmUnlockReport report, uint guid, int step)
    {
        var (_, row) = ReadRefittableCard(player, guid);
        if (step < 1 || step > row.MaxRefit)
            throw new ArgumentException($"这张卡的改造阶段请输入 1 到 {row.MaxRefit}。");
        int mission = row.Steps[step - 1].MissionId;
        if (mission <= 0) throw new ArgumentException("这个改造阶段没有关联任务。");
        return CompleteTask(player, report, 3, mission);
    }
}
