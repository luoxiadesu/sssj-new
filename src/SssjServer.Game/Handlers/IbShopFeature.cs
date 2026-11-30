using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

/// <summary>
/// Shared purchase handler for special supplies, the currency shop and dress shop.
/// Real-money catalog entries use the existing explicit local entitlement service.
/// In-game purchases validate, pay and grant under one saved player transaction;
/// the legacy client receives numeric Error and a GDPLN reward array.
/// </summary>
public sealed class IbShopFeature : IGameFeature, IGamePulseFeature
{
    /// <summary><c>LuaCall.DoRecharge</c>（<c>LuaCall.lua:452</c>）。</summary>
    public const int CmdDoRecharge = 10000;

    /// <summary>礼包商店（<c>IBLogic.TYPE_IBSHOP</c>，<c>IBLogic.lua:32</c>）。</summary>
    public const int TypeIbShop = 1;

    /// <summary>充值道具商店（<c>IBLogic.TYPE_IBITEM</c>，<c>IBLogic.lua:33</c>）。</summary>
    public const int TypeIbItem = 2;

    /// <summary>购买记录任务值组（<c>IBLogic.GROUP</c>，<c>IBLogic.lua:3</c>）。</summary>
    public const int TaskGroup = 42;

    /// <summary>ibshop 记录的 id 偏移（<c>IBLogic.IBSHOP_TASKID</c>，<c>IBLogic.lua:7</c>）。</summary>
    public const int IbShopTaskOffset = 10000;

    /// <summary>成功（<c>Error</c> 是数值比较 ⇒ 必须显式给 0）。</summary>
    public const int ErrOk = 0;

    /// <summary>商品不存在（<c>IBLogic.lua:950/816</c>）。</summary>
    public const int ErrNoGoods = 20074;

    /// <summary>超出限购（<c>IBLogic.lua:981</c>）。</summary>
    public const int ErrLimitReached = 20075;

    /// <summary>不在上架期（<c>IBLogic.lua:965/972</c>）。</summary>
    public const int ErrOutOfTime = 20078;

    /// <summary>等级不足（<c>IBLogic.lua:956</c>）。</summary>
    public const int ErrLevel = 20079;

    /// <summary>
    /// ★ 本域自定：真钱商品本服不支持。
    /// 20073 在客户端没有专门分支 ⇒ 会走 <c>:809</c> 的通用路径弹
    /// <c>ui.Error.20073</c>（查不到文案就显示原始 key，属可接受降级），
    /// 关键是**明确拒绝而不是静默**。
    /// </summary>
    public const int ErrRealMoneyUnsupported = 20073;

    private GameFeatureContext _ctx = null!;
    private IbShopTable _table = IbShopTable.Empty;
    internal LocalPurchaseService Local {get;private set;}=null!;
    public void OnPlayerPulse(ClientSession session,Player player)=>Local.Pulse(session,player);

    public string Name => "内购商店购买（LuaCall 10000：特殊补给 / 地球币矿池 / 十面妆造）";

    public void Install(GameFeatureContext ctx)
    {
        _ctx = ctx;
        _table = IbShopTable.Load(Path.GetFullPath(ctx.Options.SettingDirectory));
        Local=new LocalPurchaseService(ctx,_table);
        ctx.OnPlayerPrepare((_,p)=>Local.Refresh(null,p));
        ctx.MapLuaCall(340,Local.BuyPass);
        ctx.MapLuaCall(CmdDoRecharge, OnDoRecharge);
    }

    private Task OnDoRecharge(ClientSession session, int cmd, JsonNode? param)
    {
        if(session.Tag is not Player player)return Task.CompletedTask;
        var obj=param as JsonObject;
        int type=ReadInt(obj?["Type"],-1),id=ReadInt(obj?["Id"],-1);
        if(Local.Handles(type,id))return Local.Purchase(session,cmd,type,id,obj);
        lock(player)return PurchaseCurrencyGoods(session,player,type,id);
    }
    private Task PurchaseCurrencyGoods(ClientSession session,Player player,int type,int id)
    {
        if(type!=TypeIbShop){Reply(session,type,id,ErrNoGoods);return Task.CompletedTask;}
        var goods=_table.Get(id);
        if(goods is null || goods.IsRealMoney || goods.IsHide){Reply(session,type,id,ErrNoGoods);return Task.CompletedTask;}
        long now=Local.Clock().ToUnixTimeSeconds();
        if(goods.Level>player.Level){Reply(session,type,id,ErrLevel);return Task.CompletedTask;}
        if(!goods.IsOnSaleAt(now) && id is not (1008 or 1015)){Reply(session,type,id,ErrOutOfTime);return Task.CompletedTask;}
        int taskId=checked(IbShopTaskOffset+id),bought=player.GetTask(TaskGroup,taskId);
        if(goods.LimitType>0 && bought>=goods.LimitTimes){Reply(session,type,id,ErrLimitReached);return Task.CompletedTask;}
        int price=goods.PriceAt(now),moneyId=ResolveMoneyId(goods.Currency);
        if(price<0 || moneyId<=0 || bought<0 || bought==int.MaxValue || !ValidGoodsReward(goods.Gdpl))
        {Reply(session,type,id,ErrNoGoods);return Task.CompletedTask;}
        var changed=new List<int>();var granted=new RewardGrantResult();
        try
        {
            using var mutation=new ActivityMutation(player);
            if(!ShopFeature.TrySpendMoney(player,moneyId,price,changed))
            {Reply(session,type,id,ErrNoGoods);return Task.CompletedTask;}
            _ctx.Rewards.Grant(player,[goods.Gdpl!],RewardSource.Extra,granted);
            if(granted.IsEmpty)throw new InvalidDataException("No purchasable reward");
            if (id is 1008 or 1015)
            {
                var birthdayTasks = new List<KeyValuePair<uint, int>>();
                BirthdayProgress.RefreshDerived(_ctx.Missions, player, birthdayTasks);
                foreach (var task in birthdayTasks) granted.NoteTask(task.Key, task.Value);
            }
            player.SetTask(TaskGroup,taskId,bought+1);
            _ctx.Store.SaveRequired(player);mutation.Commit();
        }
        catch(Exception ex)
        {
            Log.Warn("[ibshop] transaction rolled back: "+ex.Message);
            Reply(session,type,id,ErrNoGoods);return Task.CompletedTask;
        }
        GameNotify.PushMoney(session,player,changed);
        GameNotify.PushRewards(session,player,granted);
        GameNotify.PushTaskValues(session,[new KeyValuePair<uint,int>(Player.ComposeTaskId(TaskGroup,taskId),bought+1)]);
        Reply(session,type,id,ErrOk,BuildItemList(granted));
        return Task.CompletedTask;
    }
    private bool ValidGoodsReward(int[]? a,int depth=0)
    {
        if(a is null || a.Length<5 || a.Take(5).Any(v=>v<=0) || depth>=8)return false;
        var tpl=_ctx.ItemTemplates.Get((uint)a[0],(uint)a[1],(uint)a[2],(uint)a[3]);
        if(tpl is null)return false;
        if(tpl.ClassName!="IBGiftAuto")return true;
        if(!int.TryParse(tpl.ExtParam1,out int box) || _ctx.Rewards.Boxes is not {} boxes || !boxes.Has(box))return false;
        var entries=boxes.Get(box);
        return entries.Count>0 && entries.All(e=>e.ObtainType==ItemBoxEntry.TypeFix && ValidGoodsReward(e.Gdpl,depth+1));
    }

    /// <summary>
    /// <c>Currency</c> 列 → 服务端货币 id。
    ///
    /// 表头原文「货币类型,-1货币-2钻石-3金币 &gt;0对应代币表」：
    /// <list type="bullet">
    ///   <item><c>-2</c> → 钻石。★ 用**免费钻石**（<see cref="MoneyType.FreeDiamond"/>）：
    ///     付费钻石在私服里无从获得，用它会让所有钻石商品永远买不起。</item>
    ///   <item><c>-3</c> → 金币。</item>
    ///   <item><c>&gt; 0</c> → 代币 id 就是它本身（与抽卡的 <c>CashType</c> 同构，
    ///     例 62 = 造型U型夹 <c>MoneyLogic.eMoneyType_Hairpin</c>、
    ///     63 = U型夹 <c>eMoneyType_FreeHairpin</c>，<c>MoneyLogic.lua:57/58</c>）。</item>
    /// </list>
    /// </summary>
    internal static int ResolveMoneyId(int currency) => currency switch
    {
        IbShopGoods.CurrencyDiamond => MoneyType.FreeDiamond,
        IbShopGoods.CurrencyGold => MoneyType.Gold,
        _ => currency,
    };

    /// <summary>
    /// 组 <c>tbItem</c>：客户端按**数组**消费（<c>v[1]</c>/<c>v[2]</c>，<c>IBLogic.lua:884</c>），
    /// 且 <c>ipairs</c> 对 nil 会抛 ⇒ 没有物品也要给空数组。
    /// </summary>
    internal static JsonArray BuildItemList(RewardGrantResult granted)
    {
        var arr = new JsonArray();
        foreach (var r in granted.Rewards)
        {
            arr.Add(new JsonArray
            {
                (int)r.Genre, (int)r.Detail, (int)r.Particular, (int)r.Level, (int)r.Count,
            });
        }
        return arr;
    }

    /// <summary>
    /// 回包。★ <c>Error</c> 是**大写 + 数值比较**（<c>IBLogic.lua:798</c>）——
    /// 成功必须显式给 0，且 <c>tbItem</c> 一律给（空数组也行）。
    /// </summary>
    private void Reply(ClientSession session, int type, int id, int error, JsonArray? items = null)
        => _ctx.LuaCalls.CallClient(session, CmdDoRecharge, new JsonObject
        {
            ["Error"] = error,
            ["Type"] = type,
            ["Id"] = id,
            ["tbItem"] = items ?? new JsonArray(),
        });

    private static int ReadInt(JsonNode? node, int fallback = 0)
        => node is null ? fallback : int.TryParse(node.ToString(), out var v) ? v : fallback;
}
