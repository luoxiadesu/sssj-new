using System.Text.Json.Nodes;
using SssjServer.Core;

namespace SssjServer.Game.Handlers;

internal readonly record struct PhoneGrindSettings(bool FreeEnergy, int TokenMultiplier)
{
    private const string SaveKey = "phoneGrindSettings";
    internal const string PhoneServerName = "手机单机";

    internal static PhoneGrindSettings ForBattle(GameFeatureContext context, Player player)
        => context.Options.ServerName == PhoneServerName ? Read(player) : new(false, 1);

    internal static PhoneGrindSettings Read(Player player)
    {
        var saved = player.Extra.GetValueOrDefault(SaveKey) as JsonObject;
        bool free = saved?["freeEnergy"] is JsonValue energy && energy.TryGetValue<bool>(out bool enabled) && enabled;
        int multiplier = saved?["tokenMultiplier"] is JsonValue tokens &&
            tokens.TryGetValue<int>(out int value) && value is >= 1 and <= 3 ? value : 1;
        return new(free, multiplier);
    }

    internal void Write(Player player) => player.Extra[SaveKey] = new JsonObject
    {
        ["freeEnergy"] = FreeEnergy,
        ["tokenMultiplier"] = TokenMultiplier
    };

    internal static void Push(GameFeatureContext context, ClientSession session, Player player)
    {
        var settings = Read(player);
        context.LuaCalls.CallClientFunction(session, "PhoneGrindSettings", new
        {
            roleId = player.Roleid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            freeEnergy = settings.FreeEnergy,
            tokenMultiplier = settings.TokenMultiplier
        });
    }
}
