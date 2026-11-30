using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;
namespace SssjServer.Game.Handlers;

public sealed class CollectionUnlockFeature:IGameFeature
{
    public const string Function="LocalCollectionShop";
    internal const string CatalogVersion="20261111-free";
    private const string DressClaimsKey = "freeDress20261111";
    private GameFeatureContext _ctx=null!;
    private CollectionUnlockTable Table=>_ctx.Rewards.Collections!;
    internal Func<long> Clock {get;set;}=()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public string Name=>"普通账号收藏解锁与常驻外观商店";
    private static readonly HashSet<int> PledgeBackgrounds=[14,17,19,20,21,22,26];
    internal IEnumerable<CollectionUnlockTable.Entry> Catalog=>Table.Entries.Where(e=>Price(e)>0);
    internal static int Price(CollectionUnlockTable.Entry e)=>e.Kind switch{"theme" when e.Id>1=>300,"background" when e.Id>1&&!PledgeBackgrounds.Contains(e.Id)=>300,"emoji" when e.Id>22=>100,_=>0};
    public void Install(GameFeatureContext ctx)
    {
        _ctx=ctx;ctx.OnPlayerPrepare((_,p)=>Prepare(p));ctx.MapFunction(Function,OnCommand);
    }
    internal void Prepare(Player p)
    {
        lock(p){using var tx=new ActivityMutation(p);if(Table.Restore(p,Clock(),_ctx.ItemTemplates))_ctx.Store.SaveRequired(p);tx.Commit();}
    }
    private Task OnCommand(ClientSession session,string function,JsonNode? request)
    {
        if(session.Tag is not Player p)return Task.CompletedTask;
        lock(p)
        {
            string cmd=(request as JsonObject)?["sCmd"]?.ToString()??"",kind=(request as JsonObject)?["kind"]?.ToString()??"";
            int id = int.TryParse((request as JsonObject)?["id"]?.ToString(), out int n) ? n : 0;
            var e = Table.Get(kind, id);
            int price = e is null ? 0 : Price(e);
            bool free = e is not null && FreeUnlockSources.Profile.TryGetValue(kind, out var ids) && ids.Contains(id);
            var dress = kind == "dress" ? FreeUnlockSources.Dress.GetValueOrDefault(id) : default;
            var suit = dress.G > 0 ? _ctx.Rewards.Suits?.SuitForItem(dress.G, dress.D, dress.P, dress.L) : null;
            void Reply(bool ok,string error="",bool owned=false)=>_ctx.LuaCalls.CallClientFunction(session,Function,new JsonObject{["sCmd"]=cmd,["kind"]=kind,["id"]=id,["ok"]=ok,["error"]=error,["owned"]=owned,["cost"]=price,["money"]=3,["version"]=CatalogVersion,["duration"]=e?.Duration ?? 0});
            if (!(price > 0 || free || suit is not null) || cmd is not ("Quote" or "Buy"))
            { Reply(false, "unavailable"); return Task.CompletedTask; }
            long now = Clock();
            string claimKey = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var claims = p.Extra.GetValueOrDefault(DressClaimsKey) as JsonObject;
            bool owned = suit is null ? Table.Owned(p, e!, now)
                : claims?.ContainsKey(claimKey) == true || GirlDressFeature.GetSuitValue(p, suit.GirlId, suit.ModelId) > 0 || p.Items.Any(i => i.Count > 0 &&
                    (i.Genre, i.Detail, i.Particular, i.Level) == dress);
            if(cmd=="Quote"||owned){Reply(true,owned:owned);return Task.CompletedTask;}
            if((request as JsonObject)?["version"]?.ToString()!=CatalogVersion){Reply(false,"changed");return Task.CompletedTask;}
            var money=new List<int>();var rewards=new RewardGrantResult();
            try
            {
                using var tx=new ActivityMutation(p);
                if(price>0&&!ShopFeature.TrySpendMoney(p,3,price,money)){Reply(false,"insufficient");return Task.CompletedTask;}
                if (suit is null) Table.Grant(p, e!, 1, now, rewards);
                else
                {
                    _ctx.Rewards.Grant(p, [[(int)dress.G, (int)dress.D, (int)dress.P, (int)dress.L, 1]], RewardSource.Extra, rewards);
                    if (rewards.IsEmpty) throw new InvalidDataException("Missing costume reward");
                    var ledger = claims?.DeepClone().AsObject() ?? new JsonObject();
                    ledger[claimKey] = true;
                    p.Extra[DressClaimsKey] = ledger;
                }
                _ctx.Store.SaveRequired(p);tx.Commit();
            }
            catch(Exception ex){Log.Warn("[collection-shop] rolled back: "+ex.Message);Reply(false,"save");return Task.CompletedTask;}
            GameNotify.PushMoney(session,p,money);if (suit is null) GameNotify.PushTaskValues(session,rewards.ChangedTasks); else GameNotify.PushRewards(session,p,rewards); Reply(true,owned:true);
        }
        return Task.CompletedTask;
    }
}
