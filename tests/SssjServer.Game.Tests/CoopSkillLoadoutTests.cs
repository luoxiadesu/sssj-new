using SssjServer.Core.Cooperative;
using SssjServer.Game.Config;
using SssjServer.Game.Handlers;
using Xunit;

namespace SssjServer.Game.Tests;

public sealed class CoopSkillLoadoutTests
{
    private static readonly CharacterCardTable Cards = CharacterCardTable.Load(TestPaths.SettingDir);
    private static (Player Player, Item Item, CoopSkillActorBinding Binding, CharacterCardTemplate Template) Fixture()
    {
        var t = Cards.All.First();
        var p = new Player("independent-skill-test", 101);
        var item = new Item { Guid = 123, Genre = 1, Detail = t.D, Particular = t.P, Level = t.L, Count = 1 };
        item.Skills.Add(new ItemSkill { SkillId = (uint)t.TacticalSkill, SkillLevel = 3 }); p.Items.Add(item);
        var formation = new Formation { Id = 5 }; formation.Slots.Add(new FormationCardSlot { MainCardGuid = 123 }); p.Formations.Add(formation);
        return (p, item, new(42, 123, 7, 9), t);
    }

    [Fact]
    public void OwnedMainCardDefinesFrozenTacticalAllowlistAndExplicitSceneIndex()
    {
        var f = Fixture(); var originalCount = f.Player.Items.Count;
        var actor = Assert.Single(CoopSkillLoadout.Build(f.Player, Cards, 5, 2, new[] { f.Binding }, TestPaths.SettingDir));
        Assert.Equal(101ul, actor.RoleId); Assert.Equal(2, actor.PeerIndex); Assert.Equal(42, actor.GirlIndex);
        Assert.Equal(7, actor.MainSyncVersion); Assert.Equal(9, actor.MoveSyncVersion);
        Assert.Equal(new CoopAllowedSkill(f.Template.TacticalSkill, 3), Assert.Single(actor.Skills));
        f.Item.Skills[0].SkillLevel = 4; f.Player.Formations.Clear();
        Assert.Equal(3, actor.Skills[0].Level); Assert.Equal(originalCount, f.Player.Items.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void MissingOwnershipInvalidSkillLevelAndInvalidBindingFailClosed(int variant)
    {
        var f = Fixture(); var binding = f.Binding;
        if (variant == 0) f.Item.Count = 0;
        if (variant == 1) binding = binding with { MainCardGuid = 999 };
        if (variant == 2) f.Item.Skills[0].SkillLevel = 5;
        if (variant == 3) f.Player.Items.Add(f.Item);
        if (variant == 4) f.Item.Skills.Add(new ItemSkill { SkillId = (uint)f.Template.TacticalSkill, SkillLevel = 2 });
        if (variant == 5) binding = binding with { GirlIndex = -1 };
        Assert.Throws<ArgumentException>(() => CoopSkillLoadout.Build(f.Player, Cards, 5, 0, new[] { binding }, TestPaths.SettingDir));
    }

    [Fact]
    public void EveryConfiguredMainCardTacticalSkillHasAimEntry()
    {
        Assert.True(Cards.Count > 200);
        foreach (var t in Cards.All)
        {
            var f = Fixture(); f.Item.Detail = t.D; f.Item.Particular = t.P; f.Item.Level = t.L; f.Item.Skills.Clear();
            var actor = Assert.Single(CoopSkillLoadout.Build(f.Player, Cards, 5, 0, new[] { f.Binding }, TestPaths.SettingDir));
            Assert.Equal(new CoopAllowedSkill(t.TacticalSkill, 1), Assert.Single(actor.Skills));
        }
    }

    [Fact]
    public void MissingSkillConfigurationCannotEnableAdmission()
    {
        var f = Fixture();
        Assert.Throws<InvalidOperationException>(() => CoopSkillLoadout.Build(f.Player, Cards, 5, 0,
            new[] { f.Binding }, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
    }
}
