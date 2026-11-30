using System.Globalization;
using SssjServer.Core.Cooperative;
using SssjServer.Game.Config;
using SssjServer.Game.Handlers;
using Xunit;

namespace SssjServer.Game.Tests;

public sealed class FightSkillResourceTests
{
    private static readonly FightSkillTable Skills = FightSkillTable.Load(TestPaths.SettingDir);

    [Fact]
    public void FullSerializedSkillTableAndAllOwnedCardReferencesHaveResourceProfiles()
    {
        Assert.Equal(8975, Skills.Count);
        var cards = CharacterCardTable.Load(TestPaths.SettingDir);
        foreach (var card in cards.All)
            for (int level = 1; level <= 4; level++)
            {
                var profile = Assert.Single(CoopSkillResourceProfiles.Bind(new[]
                { new CoopSkillActor(101, 0, 42, 0, 0, new[] { new CoopAllowedSkill(card.TacticalSkill, level) }) }, Skills));
                Assert.True(float.IsFinite(profile.BaseCooldownSeconds)); Assert.True(profile.BaseCooldownSeconds >= 0);
                Assert.InRange(profile.MaximumCharges, 1, 6);
            }
        Assert.Equal(3, Skills.Get(20068)!.MaximumCharges);
        Assert.Equal(15f, Skills.Get(20068)!.BaseCooldownSeconds(1));
    }

    public static IEnumerable<object[]> NativeCurves()
    {
        yield return new object[] { Array.Empty<int>(), 1, 0 };
        yield return new object[] { new[] { 300 }, 4, 300 };
        yield return new object[] { new[] { 300 }, 0, 0 };
        yield return new object[] { new[] { 1, 100, 4, 50 }, 1, 100 };
        yield return new object[] { new[] { 1, 100, 4, 50 }, 2, 83 };
        yield return new object[] { new[] { 1, 100, 4, 50 }, 4, 50 };
        yield return new object[] { new[] { 1, 100, 4, 50 }, 5, 33 };
        yield return new object[] { new[] { 2, 100, 4, 50 }, 1, 50 };
        yield return new object[] { new[] { 1, -100, 4, -50 }, 2, -83 };
        yield return new object[] { new[] { 1, 100, 2, 80, 4, 40 }, 3, 60 };
        yield return new object[] { new[] { 1, 7, 4, 7 }, 8, 7 };
    }

    [Theory]
    [MemberData(nameof(NativeCurves))]
    public void LevelCurveMatchesBoundedOriginalInstructions(int[] curve, int level, int units)
    {
        var skill = new FightSkillTemplate(1, curve, 1); if (curve.Length > 0) curve[0] = int.MinValue;
        Assert.Equal(units, skill.CooldownUnits(level)); Assert.Equal(units * .05f, skill.BaseCooldownSeconds(level));
    }

    [Theory]
    [InlineData("[1,100,4]", "1")]
    [InlineData("[2,100,1,50]", "1")]
    [InlineData("[1,100,1,50]", "1")]
    [InlineData("[]", "x")]
    [InlineData("garbage", "1")]
    public void MalformedResourceConfigurationFailsClosed(string curve, string count)
    {
        string dir = Path.Combine(Path.GetTempPath(), "sssj-skill-config", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "FightSkill.txt"), "STR\tSTR\tSTR\nSkillId\tCD\tUseCount\nSkillId\tCD\tUseCount\n1\t" + curve + "\t" + count + "\n");
            Assert.Throws<InvalidDataException>(() => FightSkillTable.Load(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void UnknownOrNegativeResourceSkillCannotBind()
    {
        var actor = new CoopSkillActor(101, 0, 42, 0, 0, new[] { new CoopAllowedSkill(int.MaxValue, 1) });
        Assert.Throws<InvalidDataException>(() => CoopSkillResourceProfiles.Bind(new[] { actor }, Skills));
        actor = actor with { Skills = new[] { new CoopAllowedSkill(20068, 0) } };
        Assert.Throws<InvalidDataException>(() => CoopSkillResourceProfiles.Bind(new[] { actor }, Skills));
    }

    [Fact]
    public void SingleChargePreviewIsPureAndRecoversAtExactBoundary()
    {
        var state = CoopSkillChargeState.Full(1, 100);
        Assert.True(state.TryUse(100, 15, out var used)); Assert.Equal(1, state.Available); Assert.Equal(0, used.Available);
        Assert.False(used.TryUse(114.999f, 15, out _)); Assert.Equal(0, used.Available);
        Assert.True(used.TryUse(115, 15, out var again)); Assert.Equal(15, again.RechargeRemaining);
        Assert.Equal(0, used.Advance(115).ToNativeCooldown(1, 42, -1, 15).SkillCd);
    }

    [Fact]
    public void MultipleChargesRecoverSequentiallyWithEachUsesEffectiveDuration()
    {
        var state = CoopSkillChargeState.Full(3, 0);
        Assert.True(state.TryUse(0, 10, out state)); Assert.True(state.TryUse(1, 20, out state)); Assert.True(state.TryUse(2, 5, out state));
        Assert.False(state.TryUse(4.99f, 10, out _));
        Assert.Equal(20, state.Advance(10).RechargeRemaining); // Jumping directly to t=10 expires the first entry.
        state = state.Advance(9.99f); // Match the native trace's earlier observation that expires the short third entry.
        var t10 = state.Advance(10); Assert.Equal(1, t10.Available); Assert.Equal(5, t10.RechargeRemaining);
        Assert.Equal(1, state.Advance(14.99f).Available); Assert.Equal(2, state.Advance(15).Available);
        Assert.Equal(2, state.Advance(30).Available);
        var full = state.Advance(35); Assert.Equal(3, full.Available); Assert.Equal(0, full.PendingRecharges);
        Assert.Equal(15, full.ToNativeCooldown(20068, 42, int.MinValue, 15).SkillCd);
        Assert.True(full.TryUse(100, 7, out var next)); Assert.Equal(7, next.RechargeRemaining);
    }

    [Fact]
    public void NoIdleRechargeCreditAndZeroDurationRemainBounded()
    {
        var state = CoopSkillChargeState.Full(2, 0).Advance(1000);
        Assert.True(state.TryUse(1000, 5, out var used)); Assert.Equal(1, used.Advance(1004).Available);
        Assert.Equal(2, used.Advance(1005).Available);
        Assert.True(state.TryUse(1000, 0, out used)); Assert.Equal(2, used.Advance(1000).Available);
    }

    [Theory]
    [InlineData(float.NaN, 1)]
    [InlineData(float.PositiveInfinity, 1)]
    [InlineData(-1, 1)]
    [InlineData(0, float.NaN)]
    [InlineData(0, float.PositiveInfinity)]
    [InlineData(0, -1)]
    public void InvalidTimeOrDurationCannotChangeOriginal(float time, float duration)
    {
        var state = CoopSkillChargeState.Full(1, 0);
        Assert.Throws<ArgumentException>(() => state.TryUse(time, duration, out _)); Assert.Equal(1, state.Available);
    }

    [Fact]
    public void NativeCooldownPayloadPreservesActorAndSignedCounter()
    {
        var state = CoopSkillChargeState.Full(2, 10); state.TryUse(10, 15, out state); state = state.Advance(12);
        var cd = state.ToNativeCooldown(20068, 42, -123, 15);
        var field = CoopActorFieldCodec.EncodeField(CoopActorGroup.Player, new(11, 1, new CoopSkillCooldownsValue(new[] { cd })));
        Assert.Equal(cd, Assert.Single(((CoopSkillCooldownsValue)CoopActorFieldCodec.DecodeField(CoopActorGroup.Player, field).Value).Cooldowns));
        Assert.Equal(13, cd.SkillCd); Assert.Equal(1, cd.CurrentUseCount);
    }
}
