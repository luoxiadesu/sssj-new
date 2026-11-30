using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

/// <summary>
/// 福利页「活动成就」领奖（上行 <c>NormalActivityGetAward</c> 的 <c>nType == 1</c> 分支，
/// 覆盖Template=2活动与重开的Template=5活动262）。
/// 取证见 `work/activity-award-forensics.md` §4、台账 `docs/05` §29。
///
/// <para><b>0. ★★★ 同一个上行、两条下行通道、两种<u>相反</u>的错误约定</b></para>
/// <list type="table">
///   <item><term>活动 8 领电力（<c>nType=4</c>）</term>
///     <description>下行 <c>NormalActivityMsg</c>：**全链路无 <c>nError</c> 检查**，
///       成功不带、失败**静默不回**（<see cref="EnergyGetFeature"/>）。</description></item>
///   <item><term>本域（<c>nType=1</c>）</term>
///     <description>下行是 **<c>MissionMgrMsg</c>**（不是 `NormalActivityMsg`！），
///       <c>nMission = 0</c>，且 `MissionManager.lua:663` 是 <c>if tbParam.nError &gt; 0</c>
///       ⇒ **必须带 <c>nError</c>**（缺了 `nil &gt; 0` **抛错**），
///       **失败也必须回**（否则客户端卡遮罩 + 不弹提示）。</description></item>
/// </list>
///
/// <para><b>1. ★★★ 下行为什么是 <c>MissionMgrMsg</c>（取证 §4.4 的四步证据链）</b></para>
/// <list type="number">
///   <item><c>OnNormalActivityMsg</c>（`NormalActivityConfig.lua:1683..1788`）**没有 <c>nType == 1</c> 分支**；</item>
///   <item>客户端回调 <c>OnGetAchieveAward</c> 是**事件订阅**（`UI_NormalActivity.lua:31`
///     订阅 <c>eEventName.OnGetAchieveAward = 80</c>），不是 UI.Call；</item>
///   <item>全仓**唯一**派发点是 `MissionManager.lua:668`：<c>if tbParam.nMission == 0 then DispatchLuaEvent(...)</c>；</item>
///   <item><c>MissionManager:Dispatcher</c> 的唯一调用者是 `S2CCall.lua:85` 的 <c>S2C.MissionMgrMsg</c>。</item>
/// </list>
/// ⇒ 正确回包 = <c>sFunction="MissionMgrMsg"</c> + <c>{nMission = 0, nError = 0}</c>，
/// 也就是 <see cref="MissionFeature"/> 的成就路**已经在发的东西**。
///
/// <para><b>2. ★★ 必须「先推 pf 1026、再回包」</b></para>
/// 客户端 <c>OnGetAchieveAward()</c> **不收参数**，第一句就重查配置 + <c>OpenRightPanel</c> 重刷整页
/// ⇒ 按钮变灰靠**重读 group 18 的任务值**。反了就是「领到了但按钮还在」。
/// 与角色卡（`docs/05` §22.2）、活动 8（§3.6）同一个模式。
///
/// <para><b>3. ★ 奖励内容服务端不下发</b></para>
/// 弹窗是客户端自己按 <c>AchievementOther.awardsList</c> 拼的（§4.5）
/// ⇒ 回包只要 <c>{nMission, nError}</c>；但服务端**必须真的发那些道具**（走 pf 1031/1032）。
///
/// <para>永久八日签到在登录时同步累计进度。其他玩法的成就由各玩法登记进度。</para>
/// </summary>
public sealed class ActivityAchieveFeature : IGameFeature
{
    /// <summary>上行 sFunction（与活动 8 共用，见 <see cref="Install"/>）。</summary>
    public const string UpFunction = EnergyGetFeature.UpFunction;

    /// <summary>下行 sFunction（★ 不是 `NormalActivityMsg`）。</summary>
    public const string DownFunction = "MissionMgrMsg";

    /// <summary><c>nType == 1</c> = 成就奖励（`UI_NormalActivity.lua:657` 硬编码）。</summary>
    public const int TypeAchieve = 1;

    /// <summary><c>nMission == 0</c> = 成就路（`MissionManager.lua:667`）。</summary>
    public const int MissionAchieve = 0;

    /// <summary>成功（★ `MissionManager.lua:663` 是 <c>nError &gt; 0</c> 的数值比较 ⇒ 必须带 0）。</summary>
    public const int ErrOk = 0;

    /// <summary>该成就不存在 / 不属于这个活动。</summary>
    public const int ErrNotExist = 1;

    /// <summary>已经领过（bit0 已置）。</summary>
    public const int ErrAlreadyGot = 2;

    /// <summary>进度不足。</summary>
    public const int ErrNotFinished = 3;

    private const string EightDayLastLoginKey = "eightDaySignInLastDay";

    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    private GameFeatureContext _ctx = null!;
    private ActivityAchieveTable _activities = ActivityAchieveTable.Empty;

    public string Name => "福利页活动成就领奖（NormalActivityGetAward nType=1 → MissionMgrMsg nMission=0）";

    /// <summary>
    /// 装配。
    ///
    /// ★★ <b>用协处理器而不是 <c>MapFunction</c></b>：<c>NormalActivityGetAward</c> 的主 handler
    /// 已被 <see cref="EnergyGetFeature"/>（活动 8 领电力）持有，两边都 <c>MapFunction</c>
    /// 会**互相吞整域**（第八轮踩过并修掉的架构缺陷，`docs/05` §27.9）。
    /// 本域只认 <c>nType == 1</c>，其余返回 <c>false</c> 交回活动 8 那条路。
    /// </summary>
    public void Install(GameFeatureContext ctx)
    {
        _ctx = ctx;
        _activities = ActivityAchieveTable.Load(Path.GetFullPath(ctx.Options.SettingDirectory));
        ctx.ActivityAwards = this;
        ctx.OnPlayerPrepare(RecordEightDayLogin);
        ctx.AddFunctionCoHandler(UpFunction, OnGetAward);
    }

    private void RecordEightDayLogin(ClientSession session, Player player)
    {
        var ids = _activities.AchievesOf(ActivityAchieveTable.EightDaySignInActivity);
        if (ids.Count == 0)
            return;

        lock (player)
        {
            const int group = ActivityAchieveTable.AchieveGroup;
            int today = ActivityHubFeature.DateKey(Clock());
            player.Extra.TryGetValue(EightDayLastLoginKey, out var storedDay);
            int lastDay = ReadInt(storedDay);
            var tasks = ids.Select(id => (Id: id, Value: player.GetTask(group, id))).ToArray();
            int days = Math.Clamp(tasks.Max(task => MissionFeature.ProgressOf(task.Value)), 0, ids.Count);

            // An older save may already have progress without a recorded login date.
            // Preserve that progress and start tracking from this login.
            if (today > lastDay && (lastDay != 0 || days == 0))
                days = Math.Min(days + 1, ids.Count);

            var changes = tasks.Select(task => (task.Id, Current: task.Value,
                Next: MissionFeature.ComposeTaskValue(days, MissionFeature.ClaimedOf(task.Value))))
                .Where(task => task.Current != task.Next).ToArray();
            bool recordDay = lastDay == 0 || (today > lastDay && changes.Length > 0);
            if (!recordDay && changes.Length == 0)
                return;

            using var mutation = new ActivityMutation(player);
            foreach (var task in changes)
                player.SetTask(group, task.Id, task.Next);
            if (recordDay)
                player.Extra[EightDayLastLoginKey] = JsonValue.Create(today);
            _ctx.Store.SaveRequired(player);
            mutation.Commit();
        }
    }

    internal string GmClaimEligible(Player player, GmUnlockReport report, int activityId, out RewardGrantResult reward)
    {
        var ids = _activities.AchievesOf(activityId);
        if (ids.Count == 0) throw new ArgumentException("没有找到支持批量领奖的单机活动编号。");
        reward = new RewardGrantResult();
        int claimed = ClaimEligible(player, report, activityId, ids, reward);
        return claimed == 0 ? "该活动当前没有可领取的成就奖励。"
            : $"已领取活动 {activityId} 的 {claimed} 项成就奖励。重新打开活动页面可查看。";
    }

    internal string GmClaimReplayAwards(Player player, GmUnlockReport report, out RewardGrantResult reward)
    {
        reward = new RewardGrantResult();
        int claimed = 0;
        foreach (int activityId in _activities.ActivityIds.Order())
        {
            if (ReplayTower(activityId, EarlierTowerMissions.TowerForActivity(activityId)) == 0) continue;
            claimed += ClaimEligible(player, report, activityId, _activities.AchievesOf(activityId), reward);
        }

        return claimed == 0 ? "当前没有可领取的往期活动任务奖励。"
            : $"已领取 {claimed} 项往期活动任务奖励。重新打开活动页面可查看。";
    }

    private int ClaimEligible(Player player, GmUnlockReport report, int activityId,
        IReadOnlyList<int> ids, RewardGrantResult reward)
    {
        int earlierTower = EarlierTowerMissions.TowerForActivity(activityId);
        int towerId = ReplayTower(activityId, earlierTower);
        if (towerId > 0)
        {
            var changes = new List<KeyValuePair<uint, int>>();
            Tower21Missions.RefreshDaily(player, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), changes, towerId);
            if (earlierTower > 0) EarlierTowerMissions.Sync(player, _ctx, towerId, changes);
            if (towerId is >= 17 and <= 21) Tower21Missions.SyncSp(player, _ctx.Missions, changes, towerId);
            else if (towerId >= 22) Tower21Missions.SyncWarChessScore(player, _ctx.Missions, changes, towerId - 21);
            if (towerId == 17) Tower21Missions.SyncTower17Items(player, _ctx.Missions, changes);
            if (towerId == 18) Tower21Missions.SyncTower18Items(player, _ctx.Missions, changes);
            if (towerId == 19) Tower21Missions.SyncTower19Card(player, _ctx.Missions, changes);
            if (towerId == 20) Tower21Missions.SyncTower20Card(player, _ctx.Missions, changes);
            foreach (var change in changes) report.NoteTask(change.Key, change.Value);
        }

        int claimed = 0;
        foreach (int id in ids.Distinct())
        {
            var entry = _ctx.Missions.GetAchieveOther(id);
            if (entry is null) continue;
            int required = entry.RequiredCount(achieveKey: true);
            int current = player.GetTask(ActivityAchieveTable.AchieveGroup, id);
            int progress = MissionFeature.ProgressOf(current);
            if (required <= 0 || progress < required || MissionFeature.ClaimedOf(current) != 0) continue;
            var awards = entry.Rewards.Where(row => row.Length >= 5 && row[4] > 0).ToArray();
            if (awards.Length == 0) continue;
            int before = reward.Rewards.Count;
            _ctx.Rewards.Grant(player, awards, RewardSource.Extra, reward);
            var granted = reward.Rewards.Skip(before).GroupBy(item => ((long)item.Genre, (long)item.Detail, (long)item.Particular, (long)item.Level))
                .ToDictionary(group => group.Key, group => group.Sum(item => (long)item.Count));
            var expected = awards.GroupBy(row => ((long)row[0], (long)row[1], (long)row[2], (long)row[3]));
            if (expected.Any(group => granted.GetValueOrDefault(group.Key) != group.Sum(row => (long)row[4])) ||
                player.Money.Values.Any(balance => balance < 0))
                throw new ArgumentException("活动奖励暂时无法完整发放，本次领取未保存。请检查背包和货币余额。");
            int value = MissionFeature.ComposeTaskValue(progress, 1);
            player.SetTask(ActivityAchieveTable.AchieveGroup, id, value);
            report.NoteTask(Player.ComposeTaskId(ActivityAchieveTable.AchieveGroup, id), value);
            claimed++;
        }
        return claimed;
    }

    /// <summary>只处理 <c>nType == 1</c>；其余（含活动 8 的 <c>nType=4</c>）交回主 handler。</summary>
    private async Task<bool> OnGetAward(ClientSession session, string function, JsonNode? param)
    {
        if (session.Tag is not Player player)
            return false;

        // ★ 真机上行可能是 JsonArray（本项目踩过：JsonNode["key"] 对 JsonArray 会抛）
        if (param is not JsonObject obj)
            return false;

        int type = ReadInt(obj["nType"]);
        if (type != TypeAchieve)
            return false;

        await DoClaim(session, player,
                      activityId: ReadInt(obj["nActivityId"]),
                      achieveId: ReadInt(obj["nId"]));
        return true;
    }

    /// <summary>
    /// 领奖：校验归属 → 校验没领过 → 校验进度够 → 置 bit0 → **先推 pf 1026 + 奖励，再回包**。
    /// </summary>
    private Task DoClaim(ClientSession session, Player player, int activityId, int achieveId)
    {
        lock (player)
        {
            int earlierTower = EarlierTowerMissions.TowerForActivity(activityId);
            if (earlierTower > 0 || activityId is 205 or 210 or 222 or 224 or 239 or 262 or 276 or 285)
            {
                int towerId = ReplayTower(activityId, earlierTower);
                using var mutation = new ActivityMutation(player);
                var changes = new List<KeyValuePair<uint, int>>();
                bool reset = Tower21Missions.RefreshDaily(player, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), changes, towerId);
                if (earlierTower > 0) EarlierTowerMissions.Sync(player, _ctx, towerId, changes);
                if (towerId is >= 17 and <= 21) Tower21Missions.SyncSp(player, _ctx.Missions, changes, towerId);
                else if (towerId >= 22) Tower21Missions.SyncWarChessScore(player, _ctx.Missions, changes, towerId - 21);
                if (towerId == 17) Tower21Missions.SyncTower17Items(player, _ctx.Missions, changes);
                if (towerId == 18) Tower21Missions.SyncTower18Items(player, _ctx.Missions, changes);
                if (towerId == 19) Tower21Missions.SyncTower19Card(player, _ctx.Missions, changes);
                if (towerId == 20) Tower21Missions.SyncTower20Card(player, _ctx.Missions, changes);
                try
                {
                    if (reset || changes.Count > 0) _ctx.Store.SaveRequired(player);
                    mutation.Commit();
                }
                catch (Exception ex)
                {
                    Log.Warn($"[tower{towerId}] Failed to save activity progress: {ex.Message}");
                    Fail(session, ErrNotExist);
                    return Task.CompletedTask;
                }
                if (changes.Count > 0) GameNotify.PushTaskValues(session, changes);
            }
            return ClaimLocked(session, player, activityId, achieveId);
        }
    }

    private static int ReplayTower(int activityId, int earlierTower) => activityId switch
    {
        205 => 16, 210 => 17, 222 => 18, 224 => 19, 239 => 20, 262 => 21, 276 => 22, 285 => 23,
        _ => earlierTower,
    };

    private Task ClaimLocked(ClientSession session, Player player, int activityId, int achieveId)
    {
        // ① 该成就必须属于这个活动（防越活动领奖）
        if (!_activities.Contains(activityId, achieveId))
        {
            Fail(session, ErrNotExist);
            Log.Warn($"[session {session.Id}] 活动成就领奖：成就 {achieveId} 不属于活动 {activityId}" +
                     $"（该活动有 {_activities.AchievesOf(activityId).Count} 条）");
            return Task.CompletedTask;
        }

        // ② 成就配置必须存在（AchievementOther.txt / group 18）
        var entry = _ctx.Missions.GetAchieveOther(achieveId);
        if (entry is null)
        {
            Fail(session, ErrNotExist);
            Log.Warn($"[session {session.Id}] 活动成就领奖：成就 {achieveId} 不在 AchievementOther.txt 里");
            return Task.CompletedTask;
        }

        int taskValue = player.GetTask(ActivityAchieveTable.AchieveGroup, achieveId);
        int progress = MissionFeature.ProgressOf(taskValue);
        int claimed = MissionFeature.ClaimedOf(taskValue);

        // ③ 领过就不能再领（bit0）
        if (claimed != 0)
        {
            Fail(session, ErrAlreadyGot);
            Log.Warn($"[session {session.Id}] 活动成就领奖：活动 {activityId} 成就 {achieveId} 已领过" +
                     $"（任务值 {taskValue}，bit0=1）");
            return Task.CompletedTask;
        }

        // ④ 进度必须达到阈值。★ 成就用 assistparam[1] 选 missionMax 的第几项（achieveKey: true）
        int required = entry.RequiredCount(achieveKey: true);
        if (progress < required)
        {
            Fail(session, ErrNotFinished);
            Log.Warn($"[session {session.Id}] 活动成就领奖：活动 {activityId} 成就 {achieveId} " +
                     $"进度不足（{progress}/{required}，achieveType={entry.AchieveType}）");
            return Task.CompletedTask;
        }

        // ⑤ 置 bit0（保留进度），发奖
        using var mutation = new ActivityMutation(player);
        int newValue = MissionFeature.ComposeTaskValue(progress, 1);
        player.SetTask(ActivityAchieveTable.AchieveGroup, achieveId, newValue);
        var granted = _ctx.Rewards.Grant(player, entry.Rewards, RewardSource.Extra);
        try
        {
            _ctx.Store.SaveRequired(player);
            mutation.Commit();
        }
        catch (Exception ex)
        {
            Log.Warn($"[activity] Failed to save reward {activityId}/{achieveId}: {ex.Message}");
            Fail(session, ErrNotExist);
            return Task.CompletedTask;
        }

        // ★★ 先推数据、再回包 —— 客户端回调不收参数、靠重读 group 18 变灰按钮（类注释 §2）
        GameNotify.PushTaskValues(session, new[]
        {
            new KeyValuePair<uint, int>(
                Player.ComposeTaskId(ActivityAchieveTable.AchieveGroup, achieveId), newValue),
        });
        GameNotify.PushRewards(session, player, granted);
        Ok(session);

        Log.Info($"[session {session.Id}] 活动成就领奖：活动 {activityId} 成就 {achieveId}" +
                 $"（进度 {progress}/{required}）→ 置 bit0、发奖 {granted.Describe()}");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 成功回包：<c>MissionMgrMsg{nMission = 0, nError = 0}</c>。
    /// ★ <c>nError</c> **必须带**（`MissionManager.lua:663` 数值比较，缺了 `nil &gt; 0` 抛）。
    /// 奖励内容不下发（客户端自己按配置拼弹窗，类注释 §3）。
    /// </summary>
    private void Ok(ClientSession session)
        => _ctx.LuaCalls.CallClientFunction(session, DownFunction, new JsonObject
        {
            ["nMission"] = MissionAchieve,
            ["nError"] = ErrOk,
        });

    /// <summary>
    /// 失败回包。★ **必须回** —— 客户端 `MissionManager.lua:664` 会
    /// <c>ShowError(nError, nMission)</c> 弹提示；不回则卡遮罩且玩家不知道为什么。
    /// </summary>
    private void Fail(ClientSession session, int code)
        => _ctx.LuaCalls.CallClientFunction(session, DownFunction, new JsonObject
        {
            ["nMission"] = MissionAchieve,
            ["nError"] = code <= 0 ? ErrNotExist : code,
        });

    private static int ReadInt(JsonNode? node, int fallback = 0)
        => node is null ? fallback : int.TryParse(node.ToString(), out var v) ? v : fallback;
}
