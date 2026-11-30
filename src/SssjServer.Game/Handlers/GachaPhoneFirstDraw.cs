using System.Text.Json.Nodes;
using SssjServer.Core;

namespace SssjServer.Game.Handlers;

public sealed partial class GachaFeature
{
    private Task OnPhoneFirstDraw(ClientSession session, string function, JsonNode? param)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        lock (player)
        {
            if (PhoneNewSaveRecovery.IsNormal(player) &&
                player.Extra.GetValueOrDefault(PhoneNewSaveRecovery.DrawReceipt) is JsonObject saved)
            {
                Reply(session, FnLottery, saved.DeepClone().AsObject());
                return Task.CompletedTask;
            }
            var ticket = PhoneNewSaveRecovery.Ticket(player);
            if (param is not JsonValue value || !value.TryGetValue<bool>(out bool draw) || !draw ||
                !PhoneNewSaveRecovery.NeedsDraw(player) || ticket is null ||
                _ctx.CharacterCards.Get(1, 9, 1, 3) is null)
            {
                Reply(session, FnLottery, new JsonObject { ["err"] = "error.gacha.nolast" });
                return Task.CompletedTask;
            }

            bool first = !CardCollection.HasOwned(player, 1, 9, 1, 3);
            var reply = new JsonObject
            {
                ["bTen"] = false, ["bGetCard"] = true,
                ["tbAwards"] = new JsonArray(new JsonObject
                {
                    ["tbGDPL"] = new JsonArray(1, 9, 1, 3), ["nId"] = 0,
                    ["bHasCard"] = !first, ["bFirstGet"] = first, ["nTimes"] = 1, ["nTotalTimes"] = 1,
                }),
            };
            RewardGrantResult? grant = null;
            try
            {
                using var mutation = new ActivityMutation(player);
                if (!PhoneNewSaveRecovery.Owns(player, 9, 1, 3))
                {
                    grant = _ctx.Rewards.Grant(player, [[1, 9, 1, 3, 1]], RewardSource.Extra);
                    if (grant.ChangedItems.Count != 1) throw new InvalidDataException("Tutorial card not granted.");
                }
                ticket.Count--;
                if (ticket.Count == 0) player.Items.Remove(ticket);
                player.Extra[PhoneNewSaveRecovery.DrawReceipt] = reply.DeepClone();
                _ctx.Store.SaveRequired(player);
                mutation.Commit();
            }
            catch (Exception error)
            {
                Log.Warn($"[phone-new-save] First draw was not saved: {error.Message}");
                Reply(session, FnLottery, new JsonObject { ["err"] = "error.gacha.nolast" });
                return Task.CompletedTask;
            }
            if (grant is not null) GameNotify.PushRewards(session, player, grant);
            if (ticket.Count == 0) GameNotify.PushItemsRemoved(session, new[] { ticket });
            else GameNotify.PushItem(session, ticket);
            Reply(session, FnLottery, reply);
        }
        return Task.CompletedTask;
    }
}
