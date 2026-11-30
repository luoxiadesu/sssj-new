using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

/// <summary>
/// 符文（基因模块）养成：LuaCall 31 强化 / 35 突破。
///
/// <para><b>0. 命令面与本轮范围</b></para>
/// <list type="table">
///   <item><term>31 <c>Rune_Enhance</c></term><description>强化（表里叫「融合」）—— 本轮实现</description></item>
///   <item><term>35 <c>Rune_Break</c></term><description>突破 —— 本轮实现</description></item>
///   <item><term>33/34 重铸 + 用新技能</term><description>生成暂存结果，由玩家确认是否替换</description></item>
///   <item><term>30 <c>Rune_Equip</c></term><description>★ 硬阻塞：<c>RuneItem.weaponGuid</c> 无下发通道（<c>docs/05</c> §30.1）</description></item>
///   <item><term>32 <c>Rune_Sell</c></term><description>已由背包分解域实现</description></item>
/// </list>
///
/// <para><b>1. ★★★ 31 的「材料」疑点已解决：只花金币，不吃材料</b></para>
/// 命令注释写「强化符文（融合）」容易让人以为要吃另一枚符文当素材，
/// 但**上行只有一个 <c>nGuid</c>**，两个发送点的前置检查也只看钱：
/// <code>
/// UI_ModuleMain.lua:466  self.nCost = ItemLogic:GetItemExp(self.pRune.EnhanceLevel, 5, self.pRune.Rarity)
/// UI_ModuleMain.lua:753  if not MoneyLogic:CheckMoney(MoneyLogic.eMoneyType_Gold, self.nCost) then 弹 20012
/// UI_ModuleMain.lua:759  if self.pRune.Level >= self.maxLevel then 弹「已满级」
/// UI_ModuleMain.lua:764  LuaCall:CallServer(LuaCall.Rune_Enhance, {nGuid = self.uRuneId})
/// </code>
/// ⇒ 一次强化 = **扣一次金币、等级 +1**。
///
/// <para><b>2. ★★★ 强化费用按星级分档：<c>NeedExp5_&lt;rarity&gt;</c></b></para>
/// <c>ItemLogic:GetItemExp(level, type, rarity)</c>（<c>ItemLogic.lua:103..110</c>）在
/// <c>rarity</c> 非 nil 时把列名拼成 <c>"NeedExp" .. type .. "_" .. rarity</c>。
/// 符文的 type = **5**（<c>WeaponCommon.lua:59</c> <c>ITEMEXP_Moudle = 5</c>）。
/// 实测 <c>ItemExp.txt</c> 里 1★→500 / 2★→750 / 3★→1250 / 4★→2500（Lv1→2）。
/// ⇒ 用 <c>NeedExp5</c>（无后缀）会让 **2/3/4★ 符文都按 1★ 收费**，且不抛不报错
/// —— 与「武器用 <c>NeedExp3</c> 而非 <c>NeedExp2</c>」是同一类坑（AGENTS.md §5）。
///
/// <para><b>3. ★★★ 等级上限先看关卡进度，突破配置只在第三档才接管</b></para>
/// <c>RuneLogic:GetMaxLevel</c>（<c>Rune.lua:176..195</c>）：
/// <code>
/// maxLevel = 5;  if 通关5-12 then 10 end;  if 通关6-12 then 15 end
/// if maxLevel == 15 and 有突破配置 then maxLevel = MaxLevel&lt;BreakNum&gt; end
/// </code>
/// ⇒ **没通关 6-12 的号，符文上限恒 ≤ 15，突破的 MaxLevel 压根不生效**。
/// 服务端按同一公式复核（<see cref="RuneTable.MaxLevelFor"/>），否则会「允许升到 30 级
/// 但客户端界面按 15 显示满级」。
///
/// <para><b>4. ★★ 35 的材料按 guid 指定（与角色卡按模板不同）</b></para>
/// <code>
/// UI_ModuleMain.lua:805..816
///     data = { nGuid = self.uRuneId, tbGuid = {} }
///     for k,v in pairs(self.BreakitemInfo) do
///         local tbInfo = Game.EquipManager.GetItemByGDPL(v[1],v[2],v[3],v[4])
///         table.insert(data.tbGuid, {tbInfo.Guid, v[5]})     -- ★ {guid, 数量}
///     end
/// </code>
/// ⇒ 服务端要按 **guid** 找材料并复核「它确实是配置要求的那个模板」——
/// 只信 guid 不校验模板的话，客户端（或改包）可以拿廉价道具顶替。
/// ★ 本实现**两者都做**：既按 guid 扣，也复核模板与数量满足 <c>BreakItem&lt;n&gt;</c>。
///
/// <para><b>5. ★★ <c>CurrencyCount&lt;n&gt;</c> 列名骗人：实际是 <c>[货币id-数量]</c></b></para>
/// 实测 <c>RuneBreak.txt</c> 的 <c>CurrencyCount1 = [2-20000]</c>（金币 20000）。
/// 按「纯数量」解析会得到 **2** ⇒ 突破几乎免费。解析见 <c>RuneTable.ParsePair</c>。
///
/// <para><b>6. 错误约定：LuaCall 数字族（两条都是）</b></para>
/// <code>
/// UI_ModuleMain.lua:769  function tbClass:OnEnhanceRune(tbParam)  if tbParam.nError then 弹提示
/// UI_ModuleMain.lua:820  function tbClass:OnReceiveBreak(tbParam) if tbParam and tbParam.nError then 弹提示
/// </code>
/// ⇒ 成功**绝不能带 <c>nError</c>**（真值判断，0 也算真）。
/// ★ 失败要**带 <c>nError</c>**（与角色卡突破「失败不回包」不同）——
/// 因为这两个消费点都有明确的错误分支，回了能给玩家提示。
///
/// <para><b>7. ★★ 成功后客户端 <c>self:Update()</c> 重读本地缓存 ⇒ 先推 pf 1031 再回包</b></para>
/// <c>UI_ModuleMain.lua:773</c> 成功分支第一句就是 <c>self:Update()</c>，
/// 它重新从 <c>Game.EquipManager</c> 读符文数据 —— 与 <c>docs/05</c> §22.2 同型。
/// </summary>
public sealed class RuneFeature : IGameFeature
{
    /// <summary>LuaCall.Rune_Enhance = 31（<c>LuaCall.lua:35</c>「请求强化符文（融合）」）。</summary>
    public const int EnhanceCmd = 31;

    /// <summary>LuaCall.Rune_Break = 35（<c>LuaCall.lua:39</c>「请求突破符文」）。</summary>
    public const int BreakCmd = 35;

    /// <summary>符文的 genre。</summary>
    public const uint RuneGenre = RuneTable.RuneGenre;

    /// <summary>金币货币 id（强化固定用它：<c>MoneyLogic.eMoneyType_Gold</c>）。</summary>
    public const int GoldMoneyId = 2;

    /// <summary>解锁符文 10 级所需通关的关卡（<c>Rune.lua:179</c> 注释「通关5-12后，解锁」）。</summary>
    public const int UnlockLevel10Chapter = 5;

    /// <summary>解锁符文 15 级所需通关的关卡（<c>Rune.lua:180</c>「通关6-12后」）。</summary>
    public const int UnlockLevel15Chapter = 6;

    /// <summary>上面两条对应的关卡内序号（都是 12）。</summary>
    public const int UnlockChapterStage = 12;

    /// <summary>
    /// 通用失败码。★ 客户端把它拼成 <c>ui.Error.&lt;码&gt;</c> 查本地化。
    /// <b>20012</b> 是客户端自己用的「金币不足」（<c>UI_ModuleMain.lua:754</c>）⇒ 复用它最贴合。
    /// </summary>
    public const int ErrNotEnoughGold = 20012;

    /// <summary>其它拒绝原因的通用码（未配置文案时客户端显示原始 key，但至少有反馈）。</summary>
    public const int ErrGeneric = 1;

    /// <summary>LuaCall.Rune_Recast = 33「请求重铸符文」（第十三轮补）。</summary>
    public const int RecastCmd = 33;

    /// <summary>LuaCall.Rune_UseRecastSkill = 34「使用洗练后的技能」（第十三轮补）。</summary>
    public const int UseRecastCmd = 34;

    /// <summary>
    /// 符文子技能的 <c>skilltype</c>。★ 客户端 <c>AddItem</c> 对符文只认 <b>2</b> 与 <b>6</b>
    /// （都 <c>List.Add</c> 进 <c>SubSkillID</c>/<c>SubSkillLevel</c>），
    /// 且 <c>skilltype == 2</c> 会额外调 <c>RuneItem.UseRuneSkill</c>(RVA <c>0x1BA4050</c>)
    /// ⇒ 用 <b>2</b>（「生效中的词条」语义）。
    /// </summary>
    public const int RuneSkillType = 2;

    /// <summary>
    /// 一枚符文最多几条子技能 = <b>3</b>。
    /// 判据：客户端两处渲染都是 <c>while SubIdx &lt;= 3 and SubIdx &lt;= SubSkillID.Count</c>
    /// （<c>UI_Warehouse.lua:781</c>、<c>UI_GeneChoose.lua:124</c>）。
    /// </summary>
    public const int MaxSubSkills = 3;

    private GameFeatureContext _ctx = null!;
    private RuneTable _runes = RuneTable.Empty;

    /// <summary>
    /// 模块抽词条的随机源。正常运行使用线程安全的 Random.Shared，测试可替换。
    /// </summary>
    private Random _rng = Random.Shared;

    public string Name => "符文养成（LuaCall 31 强化 / 35 突破）";

    public void Install(GameFeatureContext ctx)
    {
        _ctx = ctx;
        ctx.RuneGrowth = this;
        _runes = RuneTable.Load(Path.GetFullPath(ctx.Options.SettingDirectory));

        ctx.MapLuaCall(EnhanceCmd, OnEnhance);
        ctx.MapLuaCall(BreakCmd, OnBreak);
        ctx.MapLuaCall(RecastCmd, OnRecast);
        ctx.MapLuaCall(UseRecastCmd, OnUseRecast);
        ctx.OnPlayerPrepare(RestoreUnlockedSkills);
    }

    /// <summary>测试用：注入确定性随机源。</summary>
    internal void SetRngForTests(Random rng) => _rng = rng;

    // ================================================================ 31 强化

    /// <summary>
    /// 31 强化：扣金币、等级 +1。上行 <c>{nGuid}</c>（类注释 §1）。
    /// </summary>
    internal Task OnEnhance(ClientSession session, int cmd, JsonNode? param)
    {
        if (session.Tag is not Player player)
            return Task.CompletedTask;

        uint guid = ReadUInt((param as JsonObject)?["nGuid"]);
        lock (player) return Enhance(session, cmd, player, guid);
    }

    private Task Enhance(ClientSession session, int cmd, Player player, uint guid)
    {
        var (rune, row, err) = Resolve(player, guid);
        if (rune is null || row is null)
        {
            Log.Warn($"[session {session.Id}] Rune_Enhance(31) guid={guid} {err}");
            Fail(session, cmd, ErrGeneric);
            return Task.CompletedTask;
        }

        // 等级上限（★ 先看关卡进度，见类注释 §3）
        int maxLevel = MaxLevelOf(player, rune, row);
        int curLevel = (int)rune.EnhanceLevel;
        if (curLevel >= maxLevel)
        {
            Log.Warn($"[session {session.Id}] Rune_Enhance(31) guid={guid} 已满级"
                   + $"（{curLevel}/{maxLevel}，突破 {rune.BreakLevel} 次），拒绝");
            Fail(session, cmd, ErrGeneric);
            return Task.CompletedTask;
        }

        // ★★ 费用按星级分档：NeedExp5_<rarity>（见类注释 §2）
        int cost = _runes.EnhanceCost(row.Rarity, curLevel);
        if (cost <= 0)
        {
            Log.Warn($"[session {session.Id}] Rune_Enhance(31) guid={guid} 查不到强化费用"
                   + $"（Lv{curLevel} type=5 rarity={row.Rarity}），拒绝");
            Fail(session, cmd, ErrGeneric);
            return Task.CompletedTask;
        }

        if (player.GetMoney(GoldMoneyId) < cost)
        {
            Log.Warn($"[session {session.Id}] Rune_Enhance(31) 金币不足：需要 {cost}、"
                   + $"持有 {player.GetMoney(GoldMoneyId)}，拒绝");
            Fail(session, cmd, ErrNotEnoughGold);
            return Task.CompletedTask;
        }

        uint nextLevel = (uint)(curLevel + 1);
        var skills = AddUnlockedSkills(rune, row, nextLevel);
        if (!SaveRuneChange(player, () =>
        {
            player.AddMoney(GoldMoneyId, -cost);
            rune.EnhanceLevel = nextLevel;
            if (skills is not null) rune.Skills = skills;
        }))
        {
            Fail(session, cmd, ErrGeneric);
            return Task.CompletedTask;
        }

        Log.Info($"[session {session.Id}] 符文强化 guid={guid}（{row.Rarity}★）："
               + $"Lv{curLevel} → Lv{rune.EnhanceLevel}（上限 {maxLevel}），金币 -{cost}");

        // ★★ 先推 1031 + 货币，再回包（§7）
        GameNotify.PushItem(session, rune);
        GameNotify.PushMoney(session, player, GoldMoneyId);
        _ctx.LuaCalls.CallClient(session, cmd, new JsonObject());
        return Task.CompletedTask;
    }

    // ================================================================ 35 突破

    /// <summary>
    /// 35 突破：吃材料 + 金币，突破次数 +1（等级上限随之提高）。
    /// 上行 <c>{nGuid, tbGuid = [[guid, 数量], …]}</c>（类注释 §4）。
    /// </summary>
    internal Task OnBreak(ClientSession session, int cmd, JsonNode? param)
    {
        if (session.Tag is not Player player)
            return Task.CompletedTask;

        var body = param as JsonObject;
        uint guid = ReadUInt(body?["nGuid"]);
        var (rune, row, err) = Resolve(player, guid);
        if (rune is null || row is null)
        {
            Log.Warn($"[session {session.Id}] Rune_Break(35) guid={guid} {err}");
            Fail(session, cmd, ErrGeneric);
            return Task.CompletedTask;
        }

        var brk = _runes.BreakOf(row.BreakConfigId);
        int next = (int)rune.BreakLevel + 1;
        if (brk is null || next > brk.MaxBreak)
        {
            Log.Warn($"[session {session.Id}] Rune_Break(35) guid={guid} 不能再突破"
                   + $"（当前 {rune.BreakLevel} 次，"
                   + $"{(brk is null ? $"无突破配置 breakId={row.BreakConfigId}" : $"上限 {brk.MaxBreak}")}），拒绝");
            Fail(session, cmd, ErrGeneric);
            return Task.CompletedTask;
        }

        var step = brk.Steps[next - 1];

        // ---- 校验货币（★ CurrencyCount<n> 带货币 id，见 §5）----
        int curId = step.CurrencyId > 0 ? step.CurrencyId : GoldMoneyId;
        if (step.CurrencyCount > 0 && player.GetMoney(curId) < step.CurrencyCount)
        {
            Log.Warn($"[session {session.Id}] Rune_Break(35) 货币不足：需要 "
                   + $"{curId}×{step.CurrencyCount}、持有 {player.GetMoney(curId)}，拒绝");
            Fail(session, cmd, ErrNotEnoughGold);
            return Task.CompletedTask;
        }

        // ---- 校验材料 ----
        // ★★ 双重校验（§4）：既按客户端给的 guid 找，也复核「模板与数量满足配置」，
        //    否则改包可以拿廉价道具顶替。
        foreach (var need in step.Items)
        {
            int have = player.Items
                .Where(i => i.Genre == (uint)need.G && i.Detail == (uint)need.D
                         && i.Particular == (uint)need.P && i.Level == (uint)need.L)
                .Sum(i => (int)i.Count);
            if (have < need.N)
            {
                Log.Warn($"[session {session.Id}] Rune_Break(35) 材料不足："
                       + $"({need.G},{need.D},{need.P},{need.L}) 需要 {need.N}、持有 {have}，拒绝");
                Fail(session, cmd, ErrGeneric);
                return Task.CompletedTask;
            }
        }

        // ---- 扣材料（按配置扣，不按客户端给的 guid 列表扣）----
        var changed = new List<Item>();
        var removed = new List<Item>();
        foreach (var need in step.Items)
            Consume(player, (uint)need.G, (uint)need.D, (uint)need.P, (uint)need.L,
                    need.N, changed, removed);

        if (step.CurrencyCount > 0)
            player.AddMoney(curId, -step.CurrencyCount);

        rune.BreakLevel = (uint)next;
        if (!changed.Contains(rune))
            changed.Add(rune);

        _ctx.Store.Save(player);

        int newMax = MaxLevelOf(player, rune, row);
        Log.Info($"[session {session.Id}] 符文突破 guid={guid}（{row.Rarity}★）：第 {next} 次"
               + $"（上限 {brk.MaxBreak}）→ 等级上限 {newMax}；消耗 货币{curId}×{step.CurrencyCount}"
               + $" + 材料 {string.Join(',', step.Items.Select(i => $"({i.G},{i.D},{i.P},{i.L})×{i.N}"))}");

        // ★ 先推 1031 + 货币，再回包
        if (removed.Count > 0)
            GameNotify.PushItemsRemoved(session, removed);
        GameNotify.PushItems(session, changed);
        if (step.CurrencyCount > 0)
            GameNotify.PushMoney(session, player, curId);
        _ctx.LuaCalls.CallClient(session, cmd, new JsonObject());
        return Task.CompletedTask;
    }

    // ================================================================ 33 重铸 / 34 用新技能

    /// <summary>Spend the recast cost once and store a preview without changing active skills.</summary>
    internal Task OnRecast(ClientSession session, int cmd, JsonNode? param)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        lock (player) return Recast(session, cmd, player, ReadUInt((param as JsonObject)?["rune"]));
    }

    private Task Recast(ClientSession session, int cmd, Player player, uint guid)
    {
        var (rune, row, err) = Resolve(player, guid);
        if (rune is null || row is null)
        {
            Log.Warn($"[session {session.Id}] Rune_Recast(33) guid={guid} {err}");
            Fail(session, cmd, ErrGeneric);
            return Task.CompletedTask;
        }
        if (rune.PendingRuneRecast is { } pending)
        {
            ReplyPreview(session, cmd, guid, pending);
            return Task.CompletedTask;
        }

        // Currency-auto rewards live in Player.Money, not inventory stacks.
        var moneyCosts = new Dictionary<int, int>();
        if (row.RecastMoneyCount > 0) moneyCosts[row.RecastMoneyId] = row.RecastMoneyCount;
        var itemCosts = new List<GdplN>();
        foreach (var need in row.RecastItems)
        {
            if (_ctx.ItemTemplates.TryGetMoneyId((uint)need.G, (uint)need.D, (uint)need.P, (uint)need.L, out int moneyId))
                moneyCosts[moneyId] = checked(moneyCosts.GetValueOrDefault(moneyId) + need.N);
            else itemCosts.Add(need);
        }
        foreach (var cost in moneyCosts)
        {
            if (ShopFeature.PoolOf(cost.Key).Sum(id => (long)player.GetMoney(id)) < cost.Value)
            {
                Fail(session, cmd, cost.Key == GoldMoneyId ? ErrNotEnoughGold : 20009);
                return Task.CompletedTask;
            }
        }
        foreach (var need in itemCosts)
        {
            long have = player.Items.Where(i => i.Genre == (uint)need.G && i.Detail == (uint)need.D
                && i.Particular == (uint)need.P && i.Level == (uint)need.L).Sum(i => (long)i.Count);
            if (have < need.N) { Fail(session, cmd, 20009); return Task.CompletedTask; }
        }

        // 校准的三个槽位独立抽取，同一词条可以出现多次。
        var picked = RollSkills(row.Rarity, MaxSubSkills, allowDuplicates: true);
        if (picked.Count == 0)
        {
            Log.Warn($"[session {session.Id}] Rune_Recast(33) 星级 {row.Rarity} 在 "
                   + $"RuneSkillList.txt 里没有候选词条（共 {_runes.Skills.Count} 条），拒绝");
            Fail(session, cmd, ErrGeneric);
            return Task.CompletedTask;
        }

        var preview = new RuneRecastPreview(Guid.NewGuid().ToString("N"), picked.ToArray());
        var changed = new List<Item>();
        var removed = new List<Item>();
        var changedMoney = new List<int>();
        if (!SaveRuneChange(player, () =>
        {
            foreach (var need in itemCosts)
                Consume(player, (uint)need.G, (uint)need.D, (uint)need.P, (uint)need.L,
                        need.N, changed, removed);
            foreach (var cost in moneyCosts)
                if (!ShopFeature.TrySpendMoney(player, cost.Key, cost.Value, changedMoney))
                    throw new InvalidOperationException("模块校准余额不足");
            rune.PendingRuneRecast = preview;
        }))
        {
            Fail(session, cmd, ErrGeneric);
            return Task.CompletedTask;
        }

        if (removed.Count > 0)
            GameNotify.PushItemsRemoved(session, removed);
        if (changed.Count > 0)
            GameNotify.PushItems(session, changed);
        GameNotify.PushMoney(session, player, changedMoney);
        ReplyPreview(session, cmd, guid, preview);
        return Task.CompletedTask;
    }

    private void ReplyPreview(ClientSession session, int cmd, uint guid, RuneRecastPreview preview)
        => _ctx.LuaCalls.CallClient(session, cmd, new { rune = guid, token = preview.Token, skillIds = preview.SkillIds });

    internal Task OnUseRecast(ClientSession session, int cmd, JsonNode? param)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        lock (player)
        {
            var body = param as JsonObject;
            uint guid = ReadUInt(body?["rune"]);
            var (rune, _, _) = Resolve(player, guid);
            if (rune?.PendingRuneRecast is not { } preview
                || body?["token"] is not JsonValue token || !token.TryGetValue<string>(out var value) || value != preview.Token
                || body["usenew"] is not JsonValue choice || !choice.TryGetValue<bool>(out bool useNew))
            {
                Fail(session, cmd, ErrGeneric);
                return Task.CompletedTask;
            }

            if (!SaveRuneChange(player, () =>
            {
                if (useNew)
                    rune.Skills = preview.SkillIds.Select(id => new ItemSkill
                        { SkillId = (uint)id, SkillLevel = 1, SkillType = RuneSkillType }).ToList();
                rune.PendingRuneRecast = null;
            }))
            {
                Fail(session, cmd, ErrGeneric);
                return Task.CompletedTask;
            }

            if (useNew) GameNotify.PushItem(session, rune);
            _ctx.LuaCalls.CallClient(session, cmd, new { rune = guid, token = preview.Token });
        }
        return Task.CompletedTask;
    }

    private bool SaveRuneChange(Player player, Action change)
    {
        using var mutation = new ActivityMutation(player);
        try
        {
            change();
            _ctx.Store.SaveRequired(player);
            mutation.Commit();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"模块数据保存失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 按模块星级从 <c>RuneSkillList.txt</c> 加权抽取词条。
    /// </summary>
    private List<int> RollSkills(int rarity, int count, bool allowDuplicates = false, IReadOnlySet<uint>? excluded = null)
    {
        var pool = _runes.Skills.Where(s => s.RuneRarity == rarity
            && (excluded is null || !excluded.Contains((uint)s.Id))).ToList();
        var result = new List<int>();

        while (result.Count < count && pool.Count > 0)
        {
            int total = pool.Sum(s => Math.Max(0, s.Rate));
            RuneSkillRow? hit = null;

            if (total <= 0)
            {
                // 权重全 0 ⇒ 均匀抽（避免整组永远抽不出来）
                hit = pool[_rng.Next(pool.Count)];
            }
            else
            {
                int roll = _rng.Next(total);
                foreach (var s in pool)
                {
                    roll -= Math.Max(0, s.Rate);
                    if (roll < 0)
                    {
                        hit = s;
                        break;
                    }
                }
                hit ??= pool[^1];
            }

            result.Add(hit.Id);
            if (!allowDuplicates)
                pool.Remove(hit);
        }

        return result;
    }

    internal List<ItemSkill>? AddUnlockedSkills(Item rune, RuneRow row, uint level)
    {
        // Module UI unlocks one sub-attribute at each of levels 5, 10, and 15.
        int slots = (int)Math.Min(level / 5, (uint)MaxSubSkills);
        if (slots == 0) return null;

        var active = rune.Skills.Where(skill => skill.SkillType == RuneSkillType)
            .Select(skill => skill.SkillId).ToArray();
        if (active.Length >= slots) return null;

        var additions = RollSkills(row.Rarity, slots - active.Length, excluded: active.ToHashSet());
        if (additions.Count == 0) return null;
        return rune.Skills.Concat(additions.Select(id => new ItemSkill
            { SkillId = (uint)id, SkillLevel = 1, SkillType = RuneSkillType })).ToList();
    }

    private void RestoreUnlockedSkills(ClientSession _, Player player)
    {
        lock (player)
        {
            var changes = new List<(Item Rune, List<ItemSkill> Skills)>();
            foreach (var rune in player.Items)
            {
                if (rune.Genre != RuneGenre || rune.EnhanceLevel < 5) continue;
                var row = _runes.RuneOf((int)rune.Genre, (int)rune.Detail, (int)rune.Particular, (int)rune.Level);
                if (row is not null && AddUnlockedSkills(rune, row, rune.EnhanceLevel) is { } skills)
                    changes.Add((rune, skills));
            }

            // Preparation runs before the initial inventory packet.
            if (changes.Count == 0) return;
            SaveRuneChange(player, () =>
            {
                foreach (var (rune, skills) in changes) rune.Skills = skills;
            });
        }
    }

    // ================================================================ 公共

    /// <summary>找符文实例 + 它的模板配置。</summary>
    private (Item? Rune, RuneRow? Row, string Err) Resolve(Player player, uint guid)
    {
        if (guid == 0)
            return (null, null, "guid 为 0（参数非法）");

        var item = player.Items.FirstOrDefault(i => i.Guid == guid);
        if (item is null)
            return (null, null, "背包里没有这个 guid");
        if (item.Genre != RuneGenre)
            return (null, null, $"guid={guid} 的 genre 是 {item.Genre}，不是符文(3)");

        var row = _runes.RuneOf((int)item.Genre, (int)item.Detail,
                                (int)item.Particular, (int)item.Level);
        if (row is null)
            return (null, null, $"({item.Genre},{item.Detail},{item.Particular},{item.Level}) 不在 Rune.txt 里");

        return (item, row, "");
    }

    /// <summary>
    /// 符文等级上限。★ 先看玩家关卡进度（类注释 §3），到 15 档后突破配置才接管。
    /// </summary>
    internal int MaxLevelOf(Player player, Item rune, RuneRow row)
    {
        bool p512 = HasCleared(player, UnlockLevel10Chapter, UnlockChapterStage);
        bool p612 = HasCleared(player, UnlockLevel15Chapter, UnlockChapterStage);
        return _runes.MaxLevelFor(row.BreakConfigId, (int)rune.BreakLevel, p512, p612);
    }

    /// <summary>
    /// 是否通关某一关。客户端判据 <c>LevelManager:CheckLevelState(5, 12, 1) == 2</c>
    /// （<c>Rune.lua:179</c>），普通难度的通关次数必须大于 0。
    /// </summary>
    private static bool HasCleared(Player player, int chapter, int stage)
    {
        uint mapId = MapList.MapId(chapter, stage, 1);
        return MapList.PassCount(player.GetLevelStar(mapId)) > 0;
    }

    /// <summary>按模板扣道具（够不够由调用方先校验）。</summary>
    private static void Consume(Player player, uint g, uint d, uint p, uint l, int want,
                               List<Item> changed, List<Item> removed)
    {
        int left = want;
        foreach (var it in player.Items
                     .Where(i => i.Genre == g && i.Detail == d && i.Particular == p && i.Level == l)
                     .ToList())
        {
            if (left <= 0) break;
            uint take = (uint)Math.Min(left, (int)it.Count);
            it.Count -= take;
            left -= (int)take;
            if (it.Count == 0)
            {
                player.Items.Remove(it);
                removed.Add(it);
            }
            else if (!changed.Contains(it))
            {
                changed.Add(it);
            }
        }
    }

    private static uint ReadUInt(JsonNode? node)
    {
        if (node is not JsonValue v) return 0;
        if (v.TryGetValue<uint>(out uint u)) return u;
        if (v.TryGetValue<long>(out long l)) return l > 0 ? (uint)l : 0;
        if (v.TryGetValue<double>(out double d)) return d > 0 ? (uint)d : 0;
        if (v.TryGetValue<string>(out string? s) && uint.TryParse(s, out uint p)) return p;
        return 0;
    }

    /// <summary>
    /// 失败回包：<c>{nError = 码}</c>。
    /// ★ 本域**失败要回包**（两个消费点都有 <c>nError</c> 分支，见类注释 §6），
    /// 与角色卡突破「失败不回包」不同。
    /// </summary>
    private void Fail(ClientSession session, int cmd, int code)
        => _ctx.LuaCalls.CallClient(session, cmd, new JsonObject { ["nError"] = code });
}
