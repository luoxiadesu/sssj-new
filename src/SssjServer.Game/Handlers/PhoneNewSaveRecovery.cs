using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal static class PhoneNewSaveRecovery
{
    // Guide gacha (104) opens at 1-3 and checks for one regular single-draw ticket.
    internal const int GuideGroup = 10, GuideId = 104, GuideComplete = 4;
    internal const string DrawReceipt = "phoneFirstGuideDrawV1";
    private const string TicketIssued = "phoneFirstGuideTicketV1";
    internal static bool IsNormal(Player player) => player.Account != "offline-test";
    internal static bool Owns(Player player, uint girl, uint card, uint rank)
        => player.Items.Any(item => item.Genre == 1 && item.Detail == girl &&
            item.Particular == card && item.Level == rank && item.Count > 0);
    internal static bool Passed(Player player, int chapter, int index)
        => player.Levels.TryGetValue(MapList.MapId(chapter, index, 1), out int value) && MapList.PassCount(value) > 0;
    internal static Item? Ticket(Player player) => player.Items.FirstOrDefault(item =>
        item is { Genre: 9, Detail: 12, Particular: 1, Level: 1, Count: > 0 });

    internal static bool NeedsDraw(Player player)
        => IsNormal(player) && Passed(player, 1, 2) && !Passed(player, 2, 1) &&
            player.GetTask(GuideGroup, GuideId) < GuideComplete &&
            !player.Extra.ContainsKey(DrawReceipt);

    internal static void AddMissingTicket(Player player, RewardService rewards, RewardGrantResult result)
    {
        if (CanSupplyTicket(player))
        {
            rewards.Grant(player, [[9, 12, 1, 1, 1]], RewardSource.Extra, result);
            if (Ticket(player) is not null) player.Extra[TicketIssued] = JsonValue.Create(true);
        }
    }

    private static bool CanSupplyTicket(Player player)
        => NeedsDraw(player) && Ticket(player) is null && !player.Extra.ContainsKey(TicketIssued);

    internal static void Prepare(Player player, PlayerStore store, RewardService rewards, CharacterCardTable cards)
    {
        if (!IsNormal(player)) return;
        bool needsEileen = player.GetGirl(7) is null;
        bool needsTicket = CanSupplyTicket(player);
        if (!needsEileen && !needsTicket) return;

        lock (player)
        {
            try
            {
                using var mutation = new ActivityMutation(player);
                var granted = new RewardGrantResult();
                if (player.GetGirl(7) is null && cards.Get(1, 7, 1, 1) is not null)
                {
                    if (!Owns(player, 7, 1, 1))
                        rewards.Grant(player, [[1, 7, 1, 1, 1]], RewardSource.Extra, granted);
                    else
                        player.Girls.Add(new Girl { Girlid = 7, Level = 1, Modelid = (uint)cards.Get(1, 7, 1, 1)!.ModelId,
                            Moodvalue = 100, Vigor = 100, Flag = 1 });
                }
                AddMissingTicket(player, rewards, granted);
                store.SaveRequired(player);
                mutation.Commit();
            }
            catch (Exception error)
            {
                Log.Warn($"[phone-new-save] Could not prepare the save: {error.Message}");
            }
        }
    }
}
