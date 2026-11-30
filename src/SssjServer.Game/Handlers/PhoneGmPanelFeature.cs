using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

/// <summary>Explicit save edits for the two play modes of the local Android game.</summary>
public sealed partial class PhoneGmPanelFeature : IGameFeature
{
    public const string Function = "PhoneGmPanel";
    private const string ReceiptKey = "phoneGmPanelLastEdit";
    private const string HistoryKey = "phoneGmPanelRecentEdits";
    private const int HistoryLimit = 64;
    private GameFeatureContext _context = null!;
    private CafeTable _cafe = null!;
    private WeaponTable _weapons = null!;
    private IReadOnlyList<WeaponTable.WeaponRow> _weaponTemplates = null!;
    private RuneTable _runes = null!;
    private CardTable _cards = null!;
    private GirlLoveTable _love = null!;
    private GuideTable _guides = null!;
    private GachaTable _gacha = null!;
    private ShopTable _shop = null!;
    private Dictionary<int, int> _moneyCaps = null!;

    public string Name => "手机版 GM 面板";

    public void Install(GameFeatureContext context)
    {
        _context = context;
        if (context.Options.ServerName != PhoneGrindSettings.PhoneServerName) return;
        string directory = context.Options.SettingDirectory;
        _cafe = CafeTable.Load(directory);
        _weapons = WeaponTable.Load(directory);
        _weaponTemplates = PhoneTestAccountFeature.LoadWeapons(directory);
        _runes = RuneTable.Load(directory);
        _cards = CardTable.Load(directory);
        _love = GirlLoveTable.Load(directory);
        _guides = GuideTable.Load(directory);
        _gacha = GachaTable.Load(directory);
        _shop = ShopTable.Load(directory);
        InstallOfflineActions(directory);
        var money = SettingTable.Load(Path.Combine(directory, "MoneyDef.txt"));
        _moneyCaps = money is null ? [] : money.Rows.Where(row => money.Int(row, "MaxValue") > 0)
            .ToDictionary(row => money.Int(row, "ID"), row => money.Int(row, "MaxValue"));
        context.MapFunction(Function, Handle);
        context.OnPlayerLogin((session, player) =>
        {
            context.LuaCalls.CallClientFunction(session, "PhoneGmBountySchedule", new { openEveryDay = true });
            PhoneGrindSettings.Push(context, session, player);
        });
    }

    private Task Handle(ClientSession session, string _, JsonNode? param)
    {
        if (session.Tag is not Player player || param is not JsonObject request ||
            request["id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var id) ||
            string.IsNullOrEmpty(id) || id.Length > 64) return Task.CompletedTask;

        string? action = request["action"]?.ToString();
        lock (player)
        {
            var history = player.Extra.GetValueOrDefault(HistoryKey) as JsonObject;
            var previous = history?[id] as JsonValue;
            if (previous is not null && previous.TryGetValue<string>(out var savedMessage))
            {
                Reply(true, savedMessage);
                return Task.CompletedTask;
            }
            if (player.Extra.GetValueOrDefault(ReceiptKey) is JsonObject legacy &&
                legacy["id"]?.ToString() == id && legacy["message"]?.ToString() is { } oldMessage)
            {
                Reply(true, oldMessage);
                return Task.CompletedTask;
            }

            var report = new GmUnlockReport();
            RewardGrantResult? reward = null;
            IReadOnlyList<CafePet>? changedPets = null;
            MailEntry? mail = null;
            string message;
            try
            {
                using var mutation = new ActivityMutation(player, includeLevels: action is "story_all" or "story_one" or "prepare_save");
                int value = ReadInt(request, "value");
                message = action switch
                {
                    "status" => $"店长等级 {player.Level}\n金币 {player.GetMoney(MoneyType.Gold)}\n免费晶币 {player.GetMoney(MoneyType.FreeDiamond)}\n付费晶币 {player.GetMoney(MoneyType.PayDiamond)}\n体力 {player.Vigour}\n咖啡币 {player.GetMoney(MoneyType.CoffeeCoin)}\n咖啡馆等级 {CafeFeature.ReadState(player, _cafe).Level}",
                    "grind_status" => DescribeGrindSettings(PhoneGrindSettings.Read(player)),
                    "grind_energy" => SetGrindEnergy(player, value),
                    "grind_tokens" => SetGrindTokens(player, value),
                    "grind_claim" => (_context.ActivityAwards ?? throw new ArgumentException("缺少活动成就配置。"))
                        .GmClaimReplayAwards(player, report, out reward),
                    "gold" => SetMoney(player, report, MoneyType.Gold, "金币", value),
                    "diamond" => SetMoney(player, report, MoneyType.FreeDiamond, "免费晶币", value),
                    "pay_diamond" => SetMoney(player, report, MoneyType.PayDiamond, "付费晶币", value),
                    "vigour" => SetMoney(player, report, MoneyType.Vigour, "体力", value),
                    "coffee_coin" => SetMoney(player, report, MoneyType.CoffeeCoin, "咖啡币", value),
                    "add_diamond" => AddDiamonds(player, report),
                    "level" => SetLevel(player, report, value),
                    "cafe_level" => SetCafeLevel(player, report, value),
                    "cafe_max" => SetCafeLevel(player, report, _cafe.MaxCafeLevel),
                    "story_all" => UnlockStory(player, report),
                    "story_one" => UnlockStage(player, report, ReadInt(request, "chapter"), ReadInt(request, "stage"), ReadInt(request, "difficulty")),
                    "cards" => GrantCards(player, report),
                    "weapons" => GrantWeapons(player, report),
                    "modules" => GrantModules(player, report),
                    "card_level" => RaiseEquipment(player, report, 1, value, "普通角色卡"),
                    "weapon_level" => RaiseEquipment(player, report, 2, value, "武器"),
                    "module_level" => RaiseEquipment(player, report, 3, value, "模块"),
                    "battery" => GrantBattery(player, value, out reward),
                    "money_change" => ChangeMoney(player, report, ReadInt(request, "money"), ReadInt(request, "direction"), value),
                    "player_exp" => AddPlayerExperience(player, report, value),
                    "grant_gear" => GrantGear(player, report),
                    "grant_all" => GrantAllItems(player, report),
                    "prepare_save" => PrepareSave(player, report),
                    "guide_all" => FinishGuides(player, report),
                    "guide_skip" => WriteGuide(player, report, ReadInt(request, "guide"), GuideTable.CompleteValue),
                    "guide_reset" => WriteGuide(player, report, value, 0),
                    "tutorial" => WriteTask(player, report, 1, 15, Math.Max(6, player.GetTask(1, 15)))
                        ? "新手关卡跳过状态已保存。请重新进入游戏。" : "新手关卡已完成或跳过。",
                    "girl_exp" => AddGirlExperience(player, report, ReadInt(request, "girl"), value),
                    "girl_max" => MaxGirlExperience(player, report),
                    "touch_reset" => ResetHeadTouches(player, report),
                    "cafe_hot" => AddCafePopularity(player, report, value),
                    "girl_mood" => ChangeGirlMood(player, report, ReadInt(request, "girl"), ReadInt(request, "direction"), value),
                    "train_timer" => ShortenTraining(player, report, value),
                    "shop_reset" => ResetShopRefresh(player, value),
                    "pet_list" => PetSystem().DescribeGmPets(player),
                    "pet_add" => PetSystem().GmAddPets(player, report, ReadInt(request, "template"), value, out changedPets),
                    "pet_exp" => PetSystem().GmAdjustPets(player, report, ReadInt(request, "pet"), value, energy: false, out changedPets),
                    "pet_energy" => PetSystem().GmAdjustPets(player, report, ReadInt(request, "pet"), value, energy: true, out changedPets),
                    "pet_paws" => PetSystem().GmAddPaws(player, report, value),
                    "tour_finish" => PetSystem().GmAdjustTour(player, report, value, reset: false),
                    "tour_reset" => PetSystem().GmAdjustTour(player, report, value, reset: true),
                    "furniture_add" => AddFurniture(player, ReadInt(request, "template"), value, out reward),
                    "furniture_clear" => AdjustStoredFurniture(player, report, sell: false),
                    "furniture_sell" => AdjustStoredFurniture(player, report, sell: true),
                    "bounty_unlock" => UnlockBounties(player, report),
                    "bounty_reward_reset" => ResetBountyRewards(player, report),
                    "challenge_attempts_reset" => ResetChallengeAttempts(player, report),
                    "tower21_mark" => MarkTower21(player, report, value),
                    "sign_days" => SetSignDays(player, report, value),
                    "weapon_custom_times" => SetWeaponCustomTimes(player, report, ReadInt(request, "pool"), value),
                    "card_sync" => SetCardSync(player, report, ReadCardGuid(request), value),
                    "card_refit" => SetCardRefits(player, report, ReadCardGuid(request), value),
                    "card_refit_mission" => FinishCardRefitMission(player, report, ReadCardGuid(request), value),
                    "bounty_open" or "bounty_restore" => "单机悬赏每天开放。",
                    "formation_level" => RaiseFormation(player, report, ReadInt(request, "formation"), ReadInt(request, "kind"), value),
                    "formation_skills" => RaiseFormationSkills(player, report, ReadInt(request, "formation"), value),
                    "weapon_tune" => TuneWeapon(player, report, ReadGuid(request, "weapon"), value, ReadInt(request, "fixedSkill"),
                        ReadInt(request, "randomOne"), ReadInt(request, "randomTwo")),
                    "part_options" => PartsSystem().GmDescribePart(player, ReadGuid(request, "part")),
                    "part_custom" => PartsSystem().GmSetPart(player, report, ReadGuid(request, "part"), ReadInt(request, "first"),
                        ReadInt(request, "firstPoints"), ReadInt(request, "second"), ReadInt(request, "secondPoints"), value),
                    "part_force_dual" => WeaponPartsRefitFeature.GmSetForceDual(player, value),
                    "mail_test" => SendTestMail(player, out mail),
                    "mail_custom" => SendCustomTestMail(player, request, out mail),
                    "claim_achievements" => (_context.MissionAwards ?? throw new ArgumentException("缺少成就配置。"))
                        .GmClaimNormalAchievements(player, report, out reward),
                    "claim_activity" => (_context.ActivityAwards ?? throw new ArgumentException("缺少活动成就配置。"))
                        .GmClaimEligible(player, report, value, out reward),
                    "cafe_event_refresh" => (_context.CafeEvents ?? throw new ArgumentException("缺少咖啡馆随机事件配置。"))
                        .GmRefresh(player),
                    "inventory_clear" => ClearConsumables(player, report),
                    "pet_area_reset" => PetSystem().ResetCafePetAssignments(player),
                    "mercenary_attempts_reset" => ResetMercenaryAttempts(player, report),
                    "task_complete" => CompleteTask(player, report, ReadInt(request, "kind"), value),
                    "gacha_pity" => SetGachaCounter(player, report, ReadInt(request, "pool"), ReadInt(request, "kind"), value),
                    "item_add" => AddItem(player, request, value, out reward),
                    "item_remove" => RemoveItem(player, report, request, value),
                    _ => throw new ArgumentException("此功能尚未接入。")
                };
                if (report.ChangedItems.Any(item => item.Guid == 0) ||
                    reward?.ChangedItems.Any(item => item.Guid == 0) == true ||
                    ((report.ChangedItems.Count > 0 || reward?.ChangedItems.Count > 0) && player.NextGuid == 0))
                    throw new InvalidDataException("New inventory identifier is invalid.");
                if (action is not ("status" or "pet_list" or "part_options" or "grind_status"))
                {
                    var updated = history?.DeepClone().AsObject() ?? new JsonObject();
                    updated[id] = message;
                    if (updated.Count > HistoryLimit)
                        updated.Remove(updated.First().Key);
                    player.Extra[HistoryKey] = updated;
                    _context.Store.SaveRequired(player);
                }
                mutation.Commit();
            }
            catch (ArgumentException ex)
            {
                Reply(false, ex.Message);
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                Log.Warn($"[phone-gm] {action} failed: {ex.Message}");
                Reply(false, ex is IOException or UnauthorizedAccessException
                    ? "存档写入失败。请检查可用存储空间后再试。"
                    : "这次修改未保存。请重新进入游戏后再试。");
                return Task.CompletedTask;
            }

            if (mail is not null) MailFeature.PushMail(session, mail);
            if (reward is not null) GameNotify.PushRewards(session, player, reward);
            if (changedPets is { Count: > 0 } && GirlMoodRecovery.IsInCafe(session, player))
                CafePetFeature.PushUpdatePet(_context.LuaCalls, session, changedPets);
            GameNotify.PushMoney(session, player, report.ChangedMoney);
            foreach (var batch in report.ChangedItems.Chunk(ServerConsoleFeature.ItemPushBatch))
                GameNotify.PushItems(session, batch);
            foreach (var batch in report.RemovedItems.Chunk(ServerConsoleFeature.ItemPushBatch))
                GameNotify.PushItemsRemoved(session, batch);
            GameNotify.PushChapters(session, report.ChangedLevels);
            if (action == "grind_claim")
                GameNotify.PushTaskValues(session, report.ChangedTasks.Select(change => change.Key).Distinct()
                    .Select(key => new KeyValuePair<uint, int>(key, player.Tasks.GetValueOrDefault(key))));
            else
                GameNotify.PushTaskValues(session, report.ChangedTasks);
            foreach (var girl in report.NewGirls) GameNotify.PushGirl(session, girl);
            if (report.LevelChanged) GameNotify.PushLevelExp(session, player);
            Reply(true, message);
        }
        return Task.CompletedTask;

        void Reply(bool ok, string message)
        {
            if (action is "grind_status" or "grind_energy" or "grind_tokens")
                PhoneGrindSettings.Push(_context, session, player);
            _context.LuaCalls.CallClientFunction(session, Function, new { id, ok, message, bountyOpen = true });
        }
    }

    private static string DescribeGrindSettings(PhoneGrindSettings settings)
        => $"第 1～21 期免体力：{(settings.FreeEnergy ? "已开启" : "已关闭")}\n重刷 ACT 活动币：×{settings.TokenMultiplier}";

    private static string SetGrindEnergy(Player player, int value)
    {
        if (value is not (0 or 1)) throw new ArgumentException("免体力请填 1 开启或 0 关闭。");
        var settings = PhoneGrindSettings.Read(player) with { FreeEnergy = value == 1 };
        settings.Write(player);
        return DescribeGrindSettings(settings) + "\n重新打开关卡页面可查看当前消耗。";
    }

    private static string SetGrindTokens(Player player, int value)
    {
        if (value is < 1 or > 3) throw new ArgumentException("活动币倍率请填 1、2 或 3。");
        var settings = PhoneGrindSettings.Read(player) with { TokenMultiplier = value };
        settings.Write(player);
        return DescribeGrindSettings(settings) + "\n倍率从下次出击起生效。";
    }

    private static int ReadInt(JsonObject request, string key)
        => request[key] is JsonValue v && v.TryGetValue<int>(out int number) ? number : -1;

    private string SetMoney(Player player, GmUnlockReport report, int id, string label, int value)
    {
        if (!_moneyCaps.TryGetValue(id, out int cap)) throw new InvalidDataException("MoneyDef.txt");
        if (value < 0 || value > cap) throw new ArgumentException($"{label}请输入 0 到 {cap} 的整数。");
        int before = player.GetMoney(id);
        if (before == value) return $"{label}已经是 {value}。";
        player.SetMoney(id, value);
        report.NoteMoney(id);
        return $"{label}已保存：{before} → {value}。";
    }

    private string AddDiamonds(Player player, GmUnlockReport report)
    {
        int id = MoneyType.FreeDiamond;
        if (!_moneyCaps.TryGetValue(id, out int cap)) throw new InvalidDataException("MoneyDef.txt");
        int before = player.GetMoney(id);
        if (before >= cap) return "免费晶币已达上限。";
        return SetMoney(player, report, id, "免费晶币", (int)Math.Min((long)before + 10_000, cap));
    }

    private string SetLevel(Player player, GmUnlockReport report, int value)
    {
        int max = _context.PlayerExp.MaxLevel;
        if (value < 1 || value > max) throw new ArgumentException($"店长等级请输入 1 到 {max} 的整数。");
        if (player.Level == value) return $"店长已经是 {value} 级。";
        player.Level = value;
        player.Exp = 0;
        report.LevelChanged = true;
        return $"店长等级已设为 {value} 级，该级经验从 0 开始。";
    }

    private string SetCafeLevel(Player player, GmUnlockReport report, int value)
    {
        if (value < 1 || value > _cafe.MaxCafeLevel) throw new ArgumentException($"咖啡馆等级请输入 1 到 {_cafe.MaxCafeLevel} 的整数。");
        var state = CafeFeature.ReadState(player, _cafe);
        if (value < state.Level) throw new ArgumentException($"咖啡馆当前为 {state.Level} 级。此功能只提升等级。");
        if (!CafeFeature.WriteState(player, state with { Level = value })) return $"咖啡馆已经是 {value} 级。";
        report.NoteTask(Player.ComposeTaskId(CafeFeature.LevelTaskGroup, CafeFeature.LevelTaskId), value);
        return $"咖啡馆等级已保存为 {value} 级。重新进入咖啡馆可查看。";
    }

    private string UnlockStory(Player player, GmUnlockReport report)
    {
        var changes = _context.GmUnlock.ApplyLevels(player, mainStoryOnly: true, includeIntro: false);
        report.Merge(changes);
        return changes.ChangedLevels.Count == 0 ? "主线通关记录已经齐全。" : $"已更新 {changes.ChangedLevels.Count} 个主线关卡的通关记录。请重新打开出击界面。";
    }

    private string UnlockStage(Player player, GmUnlockReport report, int chapter, int stage, int difficulty)
    {
        if (chapter is < 1 or >= 100 || stage is < 1 or > byte.MaxValue || difficulty is < 1 or > 3 ||
            _context.Chapters.Get(chapter, stage, difficulty) is not { } config ||
            (config.Chapter, config.Index, config.Diff) != (chapter, stage, difficulty))
            throw new ArgumentException("没有找到这个主线关卡。请核对章节、关卡和难度。");
        int before = player.GetLevelStar(config.MapId);
        int after = MapList.Compose(MapList.StarMask, Math.Max(1, MapList.PassCount(before)));
        string name = $"主线 {chapter}-{stage}（{(difficulty == 3 ? "挑战" : difficulty == 2 ? "困难" : "普通")}）";
        if (before == after) return $"{name}已有通关记录。";
        player.Levels[config.MapId] = after;
        report.NoteLevel(config.MapId, after);
        return $"{name}已标记为通关。请重新打开出击界面。";
    }

    private string GrantCards(Player player, GmUnlockReport report)
    {
        report.Merge(_context.GmUnlock.ApplyCards(player, includePledgeCards: false));
        return report.NewCards == 0 ? "普通角色卡已集齐。" : $"已补齐 {report.NewCards} 张普通角色卡。";
    }

    private string GrantWeapons(Player player, GmUnlockReport report)
    {
        var owned = player.Items.Where(item => item.Genre == 2 && item.Count > 0)
            .Select(item => (item.Detail, item.Particular, item.Level)).ToHashSet();
        foreach (var template in _weaponTemplates)
        {
            if (!owned.Add((template.D, template.P, template.L))) continue;
            var item = player.AddItem(2, template.D, template.P, template.L, 1);
            item.Inlay = new WeaponInlay();
            foreach (var (skill, type) in new[] { (template.BaseSkill, 1), (template.PassiveSkill1, 2), (template.PassiveSkill2, 2) })
                if (skill > 0) item.Skills.Add(new ItemSkill { SkillId = (uint)skill, SkillLevel = 1, SkillType = type });
            report.NoteItem(item);
        }
        return report.IsEmpty ? "武器已集齐。" : $"已补齐 {report.ChangedItems.Count} 种武器。";
    }

    private string GrantModules(Player player, GmUnlockReport report)
    {
        var owned = player.Items.Where(item => item.Genre == 3 && item.Count > 0)
            .Select(item => ((int)item.Detail, (int)item.Particular, (int)item.Level)).ToHashSet();
        foreach (var template in _runes.Templates)
            if (owned.Add((template.D, template.P, template.L)))
                report.NoteItem(player.AddItem(3, (uint)template.D, (uint)template.P, (uint)template.L, 1));
        return report.IsEmpty ? "模块已集齐。" : $"已补齐 {report.ChangedItems.Count} 种模块。";
    }

    private string RaiseEquipment(Player player, GmUnlockReport report, uint genre, int value, string label, IReadOnlySet<uint>? selected = null)
    {
        if (value is < 1 or > 100) throw new ArgumentException("目标等级请输入 1 到 100 的整数。");
        var runes = _context.RuneGrowth;
        int limited = 0;
        foreach (var item in player.Items.Where(item => item.Genre == genre && item.Count > 0 &&
            (selected is null || selected.Contains(item.Guid))))
        {
            int cap;
            RuneRow? rune = null;
            if (genre == 1)
            {
                if (item.Particular == CardFeature.PldgeCardParticular ||
                    _context.CharacterCards.Get(item.Genre, item.Detail, item.Particular, item.Level) is not { } template) continue;
                cap = _cards.MaxLevelFor(template.BreakType, (int)item.BreakLevel);
            }
            else if (genre == 2)
            {
                if (_weapons.Find(item.Detail, item.Particular, item.Level) is not { } template) continue;
                cap = _weapons.MaxLevel(template.Rarity, (int)item.BreakLevel);
            }
            else
            {
                rune = _runes.RuneOf((int)item.Genre, (int)item.Detail, (int)item.Particular, (int)item.Level);
                if (rune is null || runes is null) continue;
                cap = runes.MaxLevelOf(player, item, rune);
            }
            int level = Math.Min(cap, value);
            if (item.EnhanceLevel < value && cap < value) limited++;
            if (level <= 0 || item.EnhanceLevel >= level) continue;
            item.EnhanceLevel = (uint)level;
            item.EnhanceExp = 0;
            if (rune is not null && runes!.AddUnlockedSkills(item, rune, (uint)level) is { } skills)
                item.Skills = skills;
            report.NoteItem(item);
        }
        return $"{label}已提升 {report.ChangedItems.Count} 件。{limited} 件受当前等级上限限制。";
    }


    private string ChangeMoney(Player player, GmUnlockReport report, int id, int direction, int amount)
    {
        string label = id switch
        {
            MoneyType.Gold => "金币",
            MoneyType.FreeDiamond => "免费晶币",
            MoneyType.PayDiamond => "付费晶币",
            MoneyType.Vigour => "体力",
            MoneyType.CoffeeCoin => "咖啡币",
            _ => throw new ArgumentException("请选择面板支持的货币类型。")
        };
        if (direction is not (1 or 2) || amount <= 0)
            throw new ArgumentException("方向请输入 1（增加）或 2（扣除），数量请输入正整数。");
        int cap = _moneyCaps.GetValueOrDefault(id);
        if (cap <= 0) throw new InvalidDataException("MoneyDef.txt");
        long next = (long)player.GetMoney(id) + (direction == 1 ? amount : -amount);
        return SetMoney(player, report, id, label, (int)Math.Clamp(next, 0, cap));
    }

    private string AddPlayerExperience(Player player, GmUnlockReport report, int amount)
    {
        if (amount <= 0 || amount > int.MaxValue - Math.Max(0, player.Exp))
            throw new ArgumentException("请输入有效的正整数，且总经验不得超出存档上限。");
        var result = PlayerProgress.AddMasterExp(player, _context.PlayerExp, amount);
        report.LevelChanged = true;
        return $"已增加 {amount} 点店长经验。当前 {result.Level} 级，级内经验 {result.Exp}。";
    }

    private string GrantGear(Player player, GmUnlockReport report)
    {
        GrantCards(player, report);
        var weapons = new GmUnlockReport();
        var modules = new GmUnlockReport();
        GrantWeapons(player, weapons);
        GrantModules(player, modules);
        report.Merge(weapons);
        report.Merge(modules);
        return $"已补齐普通角色卡 {report.NewCards} 张、武器 {weapons.ChangedItems.Count} 种、模块 {modules.ChangedItems.Count} 种。";
    }

    private string GrantAllItems(Player player, GmUnlockReport report)
    {
        var gear = GrantGear(player, report);
        var supplies = _context.GmUnlock.ApplyItems(player, suppliesOnly: true);
        report.Merge(supplies);
        return $"已补齐 {supplies.ChangedItems.Count} 种单机仓库道具。\n{gear}";
    }

    private string PrepareSave(Player player, GmUnlockReport report)
    {
        var gear = GrantAllItems(player, report);
        var levels = UnlockStory(player, report);
        var affection = MaxGirlExperience(player, report);
        var guides = FinishGuides(player, report);
        return string.Join("\n", gear, levels, affection, guides);
    }

    private string FinishGuides(Player player, GmUnlockReport report)
    {
        if (_guides.Count == 0) throw new ArgumentException("缺少游戏指引配置。");
        var changes = _context.GmUnlock.ApplyGuides(player);
        report.Merge(changes);
        return $"已完成 {changes.ChangedTasks.Count} 条指引。";
    }

    private string WriteGuide(Player player, GmUnlockReport report, int id, int value)
    {
        if (!_guides.All.Any(guide => guide.TaskId == id))
            throw new ArgumentException("没有找到这个指引编号。");
        if (value == GuideTable.CompleteValue && player.GetTask(GuideTable.TaskGroup, id) >= value)
            return "这条指引已经完成。";
        WriteTask(player, report, GuideTable.TaskGroup, id, value);
        return value == 0 ? "指引进度已重置。" : "当前指引已完成。";
    }

    private static bool WriteTask(Player player, GmUnlockReport report, int group, int id, int value)
    {
        if (player.GetTask(group, id) == value) return false;
        player.SetTask(group, id, value);
        report.NoteTask(Player.ComposeTaskId(group, id), value);
        return true;
    }

    private string AddGirlExperience(Player player, GmUnlockReport report, int id, int amount)
    {
        if (id <= 0 || player.GetGirl((uint)id) is not { } girl)
            throw new ArgumentException("没有找到已解锁的角色，请核对角色编号。");
        if (amount <= 0 || amount > int.MaxValue - (long)girl.Exp)
            throw new ArgumentException("请输入有效的正整数，且总经验不得超出存档上限。");
        if (!ApplyAffection(player, report, girl, amount, out var result))
            return "这名角色当前的好感度已达上限。";
        return $"已增加 {result.Added} 点好感度，当前 {girl.Level} 级。";
    }

    private string MaxGirlExperience(Player player, GmUnlockReport report)
    {
        int raised = 0;
        foreach (var girl in player.Girls)
        {
            int amount = (int)Math.Max(0, int.MaxValue - (long)girl.Exp);
            if (amount > 0 && ApplyAffection(player, report, girl, amount, out _)) raised++;
        }
        return $"已将 {raised} 名角色的好感度提升到当前上限。";
    }

    private bool ApplyAffection(Player player, GmUnlockReport report, Girl girl, int amount,
        out GirlLoveFeature.GirlExpDelta result)
    {
        if (!GirlLoveFeature.AddExp(_love, player, girl.Girlid, amount, out result)) return false;
        report.NoteGirl(girl);
        foreach (var change in GirlLoveFeature.UnlockStories(_love, player, girl.Girlid))
            report.NoteTask(change.Key, change.Value);
        return true;
    }

    private static string ResetHeadTouches(Player player, GmUnlockReport report)
    {
        WriteTask(player, report, GirlTrainFeature.HeadTouchGroup, GirlTrainFeature.HeadTouchCount, GirlTrainFeature.MaxHeadTouches);
        WriteTask(player, report, GirlTrainFeature.HeadTouchGroup, GirlTrainFeature.HeadTouchTime, 0);
        return $"已恢复 {GirlTrainFeature.MaxHeadTouches} 次摸头机会，等待间隔已清除。";
    }

    private string AddCafePopularity(Player player, GmUnlockReport report, int amount)
    {
        var state = CafeFeature.ReadState(player, _cafe);
        if (amount <= 0 || (long)state.Hot + amount > int.MaxValue)
            throw new ArgumentException("请输入有效的正整数，且总人气不得超出存档上限。");
        int total = state.Hot + amount;
        CafeFeature.WriteState(player, state with { Hot = total });
        report.NoteTask(Player.ComposeTaskId(CafeFeature.LevelTaskGroup, CafeFeature.LevelTaskId), state.Level);
        return $"咖啡馆人气已增至 {total}。重新进入咖啡馆可查看。";
    }

    private static string ChangeGirlMood(Player player, GmUnlockReport report, int id, int direction, int amount)
    {
        if (id <= 0 || player.GetGirl((uint)id) is not { } girl)
            throw new ArgumentException("没有找到已解锁的角色，请核对角色编号。");
        if (direction is not (1 or 2) || amount is < 1 or > 100)
            throw new ArgumentException("方向请输入 1（增加）或 2（扣除），心情点数请输入 1 到 100。");
        uint next = (uint)Math.Clamp((long)girl.Moodvalue + (direction == 1 ? amount : -amount), 0, 100);
        girl.Moodvalue = next;
        report.NoteGirl(girl);
        return $"角色心情已设为 {next}。重新进入咖啡馆可查看。";
    }

    private static string ShortenTraining(Player player, GmUnlockReport report, int seconds)
    {
        if (seconds is not (0 or 30))
            throw new ArgumentException("请选择立即结束计时或缩短到 30 秒。");
        int now = checked((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        int revised = checked(now + seconds);
        int updated = 0;
        foreach (var girl in player.Girls)
        {
            if (GirlTrainFeature.GetVar(player, girl.Girlid, GirlTrainFeature.VarTrainPos) <= 0 ||
                GirlTrainFeature.GetVar(player, girl.Girlid, GirlTrainFeature.VarTrainTime) <= revised) continue;
            int group = GirlLoveFeature.VarGroup(girl.Girlid);
            int task = GirlLoveFeature.VarTaskId(girl.Girlid, GirlTrainFeature.VarTrainTime);
            if (WriteTask(player, report, group, task, revised)) updated++;
        }
        return updated == 0 ? "没有符合条件的进行中特训。"
            : $"已更新 {updated} 项特训的结束时间。计时结束后可在特训界面领奖。";
    }

    private string ResetShopRefresh(Player player, int id)
    {
        if (_shop.GetShop(id) is null) throw new ArgumentException("没有找到这个商店编号。");
        ShopFeature.ShopStateOf(player, id)["rc"] = 0;
        return "商店手动刷新次数已重置。重新打开商店后可查看。";
    }

    private string CompleteTask(Player player, GmUnlockReport report, int kind, int id)
    {
        var entry = kind switch
        {
            1 => _context.Missions.GetDaily(id),
            2 => _context.Missions.GetAchieve(id),
            3 => _context.Missions.GetAchieveOther(id),
            _ => null,
        };
        if (entry is null) throw new ArgumentException("没有找到这种类型的任务或成就。");
        int required = entry.RequiredCount(kind != 1);
        if (required is <= 0 or int.MaxValue)
            throw new ArgumentException("这个任务缺少有效的完成条件。");
        int previous = player.GetTask(entry.Group, entry.Id);
        int next = Math.Max(previous, MissionFeature.ComposeTaskValue(required, previous & 1));
        return WriteTask(player, report, entry.Group, entry.Id, next)
            ? "任务已标记为完成，可到任务界面领奖。" : "任务已经完成。";
    }

    private string SetGachaCounter(Player player, GmUnlockReport report, int id, int kind, int value)
    {
        var pool = _gacha.Get(id, DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            ?? throw new ArgumentException("没有找到这个角色补给池。");
        var (offset, cap, label) = kind switch
        {
            1 => (GachaFeature.TaskProtectBegin, pool.ProtectNum, "四星保底"),
            2 => (GachaFeature.TaskProtectUpBegin, pool.ProtectUpNum, "当期概率提升保底"),
            3 => (GachaFeature.TaskPrePoolBegin, pool.UpBoxNum, "累计补给奖励"),
            _ => throw new ArgumentException("请输入有效的计数类型。"),
        };
        if (cap <= 0) throw new ArgumentException($"当前补给池没有{label}。");
        if (kind != 3) cap--;
        if (value < 0 || value > cap)
            throw new ArgumentException($"当前补给池的{label}计数不能设成这个值。");
        WriteTask(player, report, GachaFeature.TaskGroup, offset + id, value);
        return $"{label}计数已保存为 {value}。";
    }

    private ItemTemplate ReadStackTemplate(JsonObject request, int count)
    {
        if (count is < 1 or > 9999) throw new ArgumentException("道具数量请输入 1 到 9999 的整数。");
        int g = ReadInt(request, "genre"), d = ReadInt(request, "detail");
        int p = ReadInt(request, "particular"), l = ReadInt(request, "rank");
        var template = g > 4 && d >= 0 && p >= 0 && l >= 0
            ? _context.ItemTemplates.Get((uint)g, (uint)d, (uint)p, (uint)l) : null;
        if (template is null || template.AutoUse ||
            _context.ItemTemplates.TryGetMoneyId(template.G, template.D, template.P, template.L, out _))
            throw new ArgumentException("请输入有效的普通道具编号。货币、装备和自动使用类道具请用专用功能。");
        return template;
    }

    private string AddItem(Player player, JsonObject request, int count, out RewardGrantResult reward)
    {
        var template = ReadStackTemplate(request, count);
        reward = _context.Rewards.Grant(player,
            [[(int)template.G, (int)template.D, (int)template.P, (int)template.L, count]], RewardSource.Extra);
        if (reward.IsEmpty) throw new ArgumentException("这个道具无法发放，请检查数量上限。");
        return $"道具已发放，实际增加 {reward.Rewards.Sum(item => (long)item.Count)} 个。";
    }

    private string RemoveItem(Player player, GmUnlockReport report, JsonObject request, int count)
    {
        var template = ReadStackTemplate(request, count);
        var stacks = player.Items.Where(item =>
            (item.Genre, item.Detail, item.Particular, item.Level) == (template.G, template.D, template.P, template.L)
            && item.Count > 0).ToArray();
        if (stacks.Sum(item => (long)item.Count) < count)
            throw new ArgumentException("仓库里的道具数量不足。");
        int remaining = count;
        foreach (var stack in stacks)
        {
            uint used = Math.Min((uint)remaining, stack.Count);
            stack.Count -= used;
            remaining -= (int)used;
            if (stack.Count == 0)
            {
                player.Items.Remove(stack);
                report.NoteRemoved(stack);
            }
            else report.NoteItem(stack);
            if (remaining == 0) break;
        }
        return $"已扣除 {count} 个道具。";
    }

    private string GrantBattery(Player player, int count, out RewardGrantResult reward)
    {
        if (count is < 1 or > 99) throw new ArgumentException("每种电池请输入 1 到 99 个。");
        var batteries = Enumerable.Range(1, 3).Select(level => new[] { 10, 1, 1, level, count }).ToArray();
        if (batteries.Any(item => _context.ItemTemplates.Get(10, 1, 1, (uint)item[3]) is null))
            throw new InvalidDataException("Battery templates missing.");
        reward = _context.Rewards.Grant(player, batteries, RewardSource.Extra);
        if (reward.IsEmpty) throw new InvalidDataException("Battery templates missing.");
        return $"已发放小、中、大电池各 {count} 个。请到仓库或电量补充界面使用。";
    }
}
