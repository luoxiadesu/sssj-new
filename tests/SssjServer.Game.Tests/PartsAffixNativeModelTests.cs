using System.Text.Json;
using SssjServer.Game.Config;
using Xunit;

namespace SssjServer.Game.Tests;

public sealed class PartsAffixNativeModelTests
{
    [Fact]
    public void AllConfiguredAffixBoundariesMatchOriginalNativeExecution()
    {
        string proof = Path.Combine(TestPaths.RepoRoot, "reports", "weapon-parts-transactions-20261030", "native-parts.json");
        using var document = JsonDocument.Parse(File.ReadAllText(proof));
        Assert.Equal("passed", document.RootElement.GetProperty("status").GetString());
        var table = PartsRefitTable.Load(TestPaths.SettingDir); int checkedValues = 0;
        foreach (var row in document.RootElement.GetProperty("ranges").EnumerateArray())
        {
            var affix = Assert.IsType<PartsAffixRow>(table.Affix(row.GetProperty("type").GetInt32()));
            var points = row.GetProperty("points").EnumerateArray().Select(v => v.GetInt32()).ToArray();
            var levels = row.GetProperty("levels").EnumerateArray().Select(v => v.GetInt32()).ToArray();
            for (int i = 0; i < points.Length; i++)
            { Assert.Equal(levels[i], affix.LevelOf(points[i])); checkedValues++; }
        }
        Assert.Equal(2266, checkedValues);
    }

    [Fact]
    public void EmptyOrOverlappingRangesKeepTheirOriginalLevelSlotAndFirstMatch()
    {
        var row = new PartsAffixRow { LevelPoints = new IReadOnlyList<int>[]
        { Array.Empty<int>(), new[] { 3, 9 }, new[] { 5, 12 }, new[] { 20, 99 } } };
        Assert.Equal(0, row.LevelOf(2)); Assert.Equal(2, row.LevelOf(6));
        Assert.Equal(3, row.LevelOf(10)); Assert.Equal(0, row.LevelOf(100));
    }
}
