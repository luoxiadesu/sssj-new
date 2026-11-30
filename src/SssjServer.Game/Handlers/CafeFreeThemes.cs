using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Protocol.GsProto;

namespace SssjServer.Game.Handlers;

public sealed partial class HouseFeature
{
    internal const string FreeThemeFunction = "LocalCafeFreeThemes";
    internal const string FreeThemeVersion = "20261111";
    internal static readonly int[] FreeThemeIds = [10,14,17,19,21,22,25,28,31,34,38,39,42,44,45,46,47,50,51,52,53];
    private const string FreeThemeKey = "freeThemes20261111";

    private HashSet<int> ReadFreeThemes(Player player)
    {
        if (!player.Extra.TryGetValue(ExtraKey, out var house)) return [];
        if (house is not JsonObject root) throw new InvalidDataException("Invalid house state");
        if (root[FreeThemeKey] is null) return [];
        if (root[FreeThemeKey] is not JsonArray rows) throw new InvalidDataException("Invalid free-theme ledger");
        var ids = rows.Select(n => ReadInt(n, -1)).ToHashSet();
        if (ids.Any(id => !FreeThemeIds.Contains(id))) throw new InvalidDataException("Invalid free-theme receipt");
        return ids;
    }

    private Task OnFreeThemes(ClientSession session, string function, JsonNode? param)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        lock (player)
        {
            var request = param as JsonObject;
            string cmd = request?["sCmd"]?.ToString() ?? "";
            void Reply(bool ok, string error = "", int added = 0)
            {
                var rows = new JsonArray();
                if (ok)
                {
                    var claimed = ReadFreeThemes(player);
                    var have = ReadOrCreate(player, _table).Furniture.GroupBy(f => f.TemplateId)
                        .ToDictionary(g => g.Key, g => g.Count());
                    foreach (int id in FreeThemeIds)
                    {
                        var theme = _cafe.Themes[id];
                        int missing = theme.Items.GroupBy(i => i.TemplateId)
                            .Sum(g => Math.Max(0, g.Count() - have.GetValueOrDefault(g.Key)));
                        rows.Add(new JsonObject { ["id"] = id, ["claimed"] = claimed.Contains(id), ["missing"] = missing });
                    }
                }
                _ctx!.LuaCalls.CallClientFunction(session, FreeThemeFunction, new JsonObject
                { ["sCmd"] = cmd, ["ok"] = ok, ["error"] = error, ["added"] = added,
                  ["themes"] = rows, ["version"] = FreeThemeVersion });
            }
            if (cmd is not ("List" or "Claim")) { Reply(false, "unavailable"); return Task.CompletedTask; }
            var granted = new RewardGrantResult();
            bool comfortChanged = false;
            try
            {
                var claimed = ReadFreeThemes(player);
                if (cmd == "List") { Reply(true); return Task.CompletedTask; }
                if (request?["version"]?.ToString() != FreeThemeVersion) { Reply(false, "changed"); return Task.CompletedTask; }
                if (request?["ids"] is not JsonArray arr || arr.Count < 1 || arr.Count > FreeThemeIds.Length)
                { Reply(false, "unavailable"); return Task.CompletedTask; }
                var ids = arr.Select(n => ReadInt(n, -1)).ToArray();
                if (ids.Distinct().Count() != ids.Length || ids.Any(id => !FreeThemeIds.Contains(id)))
                { Reply(false, "unavailable"); return Task.CompletedTask; }
                using (var mutation = new ActivityMutation(player))
                {
                    var state = ReadOrCreate(player, _table);
                    var furniture = state.Furniture.ToList();
                    uint next = state.NextObjId;
                    var owned = ReadOwnedThemes(player);
                    foreach (int id in ids.Order())
                    {
                        if (claimed.Contains(id)) continue;
                        if (!_cafe.Themes.TryGetValue(id, out var theme)) throw new InvalidDataException("Missing cafe theme");
                        foreach (var group in theme.Items.GroupBy(i => i.TemplateId))
                        {
                            var row = _table.ItemOf(group.Key);
                            if (row is null || row.IsSystem || _table.IsPoolBlockedTemplate(group.Key))
                                throw new InvalidDataException("Invalid cafe furniture");
                            int have = furniture.Count(f => f.TemplateId == group.Key);
                            int missing = Math.Max(0, group.Count() - have);
                            if (missing > 0 && (long)have + missing > row.OwnMax)
                                throw new InvalidDataException("Furniture ownership limit");
                            if ((long)furniture.Count + missing > 2000 || (ulong)next + (ulong)missing > uint.MaxValue)
                                throw new InvalidOperationException("capacity");
                            for (int i = 0; i < missing; i++)
                            {
                                // Room 0 is storage; never apply the theme's placement over the player's layout.
                                var item = new HouseFurniture(next++, group.Key, 0, 0, 0, 0, 0, row.BizPointCount, 0);
                                furniture.Add(item); granted.NoteFurniture(item);
                            }
                        }
                        claimed.Add(id); owned.Add(id);
                    }
                    WriteState(player, new HouseState { Furniture = furniture, NextObjId = next });
                    WriteOwnedThemes(player, owned);
                    ((JsonObject)player.Extra[ExtraKey]!)[FreeThemeKey] = new JsonArray(claimed.Order().Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
                    comfortChanged = granted.ChangedFurniture.Count > 0 && _comfort.Refresh(session, player);
                    _ctx!.Store.SaveRequired(player); mutation.Commit();
                }
            }
            catch (Exception ex)
            {
                Log.Warn("[cafe-free-themes] rolled back: " + ex.Message);
                Reply(false, ex.Message == "capacity" ? "capacity" : "save"); return Task.CompletedTask;
            }
            // These original furniture IDs deliberately have no invented ItemList reward tuple.
            // Push the actual furniture notification directly (PushRewards ignores empty tuples).
            if (granted.ChangedFurniture.Count > 0)
            {
                var response = new AddFornituresRsp { Roleid = player.Roleid };
                response.NewFurnitures.AddRange(granted.ChangedFurniture.Select(BuildFurniture));
                session.Push(SssjServer.Protocol.Pf.AddFornituresRsp, response);
            }
            _comfort.Push(session, player, comfortChanged);
            Reply(true, added: granted.ChangedFurniture.Count);
        }
        return Task.CompletedTask;
    }
}
