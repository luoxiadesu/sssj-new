using SssjServer.Core.Cooperative;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal sealed record CoopSkillActorBinding(int GirlIndex, uint MainCardGuid, int MainSyncVersion, int MoveSyncVersion);

/// <summary>Freeze a narrow tactical-skill allowlist from owned formation cards and explicit scene bindings.</summary>
internal static class CoopSkillLoadout
{
    internal static IReadOnlyList<CoopSkillActor> Build(Player player, CharacterCardTable cards, uint formationId,
        byte peerIndex, IReadOnlyList<CoopSkillActorBinding> bindings, string settingDirectory)
    {
        var formations = player.Formations.Where(f => f.Id == formationId).ToArray();
        if (player.Roleid == 0 || peerIndex > 2 || formations.Length != 1 || bindings.Count is < 1 or > 3)
            throw new ArgumentException("Invalid cooperative skill formation");
        var slots = formations[0].Slots.Where(s => s.MainCardGuid != 0).ToArray();
        if (formations[0].Slots.Count is < 1 or > 3 || slots.Length != bindings.Count || slots.Select(s => s.MainCardGuid).Distinct().Count() != slots.Length
            || bindings.Any(b => b.GirlIndex < 0) || bindings.Select(b => b.GirlIndex).Distinct().Count() != bindings.Count
            || bindings.Select(b => b.MainCardGuid).Distinct().Count() != bindings.Count)
            throw new ArgumentException("Skill bindings must cover distinct owned main cards");
        var aim = SettingTable.Load(Path.Combine(settingDirectory, "FightSkillAim.txt"))
            ?? throw new InvalidOperationException("Skill aim configuration is required");
        var ids = aim.Rows.Select(row => aim.Int(row, "SkillId")).Where(id => id > 0).ToHashSet();
        var result = new List<CoopSkillActor>();
        var girls = new HashSet<uint>();
        foreach (var binding in bindings)
        {
            var slot = slots.SingleOrDefault(s => s.MainCardGuid == binding.MainCardGuid);
            var owned = player.Items.Where(i => i.Guid == binding.MainCardGuid && i.Genre == 1 && i.Count > 0).ToArray();
            if (slot is null || owned.Length != 1 || slot.UsedCardGuid != 0 && slot.UsedCardGuid != slot.MainCardGuid)
                throw new ArgumentException("Skill actor is not an owned formation main card");
            var item = owned[0];
            var template = cards.Get(item.Genre, item.Detail, item.Particular, item.Level);
            if (template is null || !girls.Add(item.Detail) || !ids.Contains(template.TacticalSkill))
                throw new ArgumentException("Missing or duplicate tactical skill actor/configuration");
            if (item.Skills.Count(s => s.SkillId == (uint)template.TacticalSkill) > 1)
                throw new ArgumentException("Duplicate owned tactical skill level");
            uint level = CardSkills.Level(item, template.TacticalSkill);
            if (level > 4) throw new ArgumentException("Invalid owned tactical skill level");
            // Only tactical skill admission is recovered here. Movement/weapon/passive grants require further scene rules.
            result.Add(new(player.Roleid, peerIndex, binding.GirlIndex, binding.MainSyncVersion, binding.MoveSyncVersion,
                Array.AsReadOnly(new[] { new CoopAllowedSkill(template.TacticalSkill, (int)level) })));
        }
        return result.AsReadOnly();
    }
}
