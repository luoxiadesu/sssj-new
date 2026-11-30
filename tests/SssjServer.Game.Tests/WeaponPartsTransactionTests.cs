using System.Text.Json.Nodes;
using SssjServer.Game.Handlers;
using Xunit;

namespace SssjServer.Game.Tests;

public sealed class WeaponPartsTransactionTests
{
    private static Item Weapon(FeatureHarness h, uint id) => Add(h, id, 2);
    private static Item Part(FeatureHarness h, uint id) => Add(h, id, 4);
    private static Item Add(FeatureHarness h, uint id, uint genre)
    {
        var item = new Item { Guid = id, Genre = genre, Detail = 1, Particular = 1, Level = 3, Count = 1 };
        h.Player.Items.Add(item); return item;
    }
    private static Task Load(FeatureHarness h, uint weapon, uint part, bool load = true) => h.DispatchLuaCallAsync(350,
        new JsonObject { ["nWeaponGuid"] = weapon, ["nPartsGuid"] = part, ["bLoad"] = load }.ToJsonString());
    private static JsonObject Reply(FeatureHarness h) => JsonNode.Parse(h.LastOutbound.Json)!["tbParam"]!.AsObject();
    private static string FilePath(FeatureHarness h) => Path.Combine(h.Module.Store.DirectoryPath, h.Player.Account + ".player.json");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedLoadOrUnloadRestoresBothSidesAndDisk(bool unload)
    {
        using var h = await FeatureHarness.CreateAsync("parts-rollback-" + unload);
        var w = Weapon(h, 5001); var p = Part(h, 6001);
        var original = w.Inlay = new WeaponInlay { Barrel = unload ? 6001u : 0u, Ammo = 7001 };
        p.OwnGuid = unload ? 5001u : 0u;
        h.Module.Store.Save(h.Player); byte[] disk = File.ReadAllBytes(FilePath(h));
        h.PushedPf.Clear(); Directory.CreateDirectory(FilePath(h) + ".tmp");
        try
        {
            await Load(h, 5001, 6001, !unload);
            Assert.Equal(1, Reply(h)["nError"]!.GetValue<int>());
            Assert.Same(original, w.Inlay); Assert.Equal(unload ? 6001u : 0u, original.Barrel);
            Assert.Equal(7001u, original.Ammo); Assert.Equal(unload ? 5001u : 0u, p.OwnGuid);
            Assert.DoesNotContain(1031, h.PushedPf); Assert.Equal(disk, File.ReadAllBytes(FilePath(h)));
        }
        finally { Directory.Delete(FilePath(h) + ".tmp"); }
    }

    [Fact]
    public async Task FailedCrossWeaponSwapRestoresAllReferencesIncludingNullInlay()
    {
        using var h = await FeatureHarness.CreateAsync("parts-swap-rollback");
        var from = Weapon(h, 5001); var to = Weapon(h, 5002); var p = Part(h, 6001);
        var original = from.Inlay = new WeaponInlay { Barrel = 6001 }; p.OwnGuid = 5001;
        h.Module.Store.Save(h.Player); byte[] disk = File.ReadAllBytes(FilePath(h));
        Directory.CreateDirectory(FilePath(h) + ".tmp");
        try
        {
            await Load(h, 5002, 6001);
            Assert.Equal(1, Reply(h)["nError"]!.GetValue<int>());
            Assert.Same(original, from.Inlay); Assert.Equal(6001u, original.Barrel);
            Assert.Null(to.Inlay); Assert.Equal(5001u, p.OwnGuid); Assert.Equal(disk, File.ReadAllBytes(FilePath(h)));
        }
        finally { Directory.Delete(FilePath(h) + ".tmp"); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPlanRenameRestoresOriginalNodeOrItsAbsence(bool existed)
    {
        using var h = await FeatureHarness.CreateAsync("parts-rename-rollback-" + existed);
        var original = new JsonObject { ["2"] = "original" };
        if (existed) h.Player.Extra[WeaponPartsFeature.PlanNameKey] = original;
        h.Module.Store.Save(h.Player); byte[] disk = File.ReadAllBytes(FilePath(h));
        Directory.CreateDirectory(FilePath(h) + ".tmp");
        try
        {
            await h.DispatchLuaCallAsync(348, "{\"id\":2,\"name\":\"replacement\"}");
            Assert.Equal(1, Reply(h)["nError"]!.GetValue<int>());
            if (existed) Assert.Same(original, h.Player.Extra[WeaponPartsFeature.PlanNameKey]);
            else Assert.False(h.Player.Extra.ContainsKey(WeaponPartsFeature.PlanNameKey));
            Assert.Equal(disk, File.ReadAllBytes(FilePath(h)));
        }
        finally { Directory.Delete(FilePath(h) + ".tmp"); }
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("5001.5")]
    [InlineData("\"5001\"")]
    [InlineData("4294967296")]
    [InlineData("null")]
    public async Task InvalidGuidCannotAliasRealInstances(string id)
    {
        using var h = await FeatureHarness.CreateAsync("parts-invalid-guid");
        var w = Weapon(h, 5001); var maximum = Weapon(h, uint.MaxValue); var p = Part(h, 6001);
        await h.DispatchLuaCallAsync(350, "{\"nWeaponGuid\":" + id + ",\"nPartsGuid\":6001,\"bLoad\":true}");
        Assert.Equal(1, Reply(h)["nError"]!.GetValue<int>());
        Assert.Null(w.Inlay); Assert.Null(maximum.Inlay); Assert.Equal(0u, p.OwnGuid);
    }

    [Fact]
    public async Task ValidUnsignedGuidAboveSignedRangeCanLoadAndPersist()
    {
        using var h = await FeatureHarness.CreateAsync("parts-uint-guid");
        var w = Weapon(h, uint.MaxValue); var p = Part(h, uint.MaxValue - 1);
        await Load(h, w.Guid, p.Guid);
        Assert.False(Reply(h).ContainsKey("nError")); Assert.Equal(p.Guid, w.Inlay!.Barrel);
        Assert.Equal(w.Guid, p.OwnGuid);
        var saved = h.Module.Store.Load(h.Player.Account)!;
        Assert.Equal(p.Guid, saved.Items.Single(i => i.Guid == w.Guid).Inlay!.Barrel);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("\"true\"")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task InvalidLoadValueCannotSilentlyUnload(string value)
    {
        using var h = await FeatureHarness.CreateAsync("parts-invalid-load");
        var w = Weapon(h, 5001); var p = Part(h, 6001);
        w.Inlay = new() { Barrel = 6001 }; p.OwnGuid = 5001;
        await h.DispatchLuaCallAsync(350, "{\"nWeaponGuid\":5001,\"nPartsGuid\":6001,\"bLoad\":" + value + "}");
        Assert.Equal(1, Reply(h)["nError"]!.GetValue<int>());
        Assert.Equal(6001u, w.Inlay.Barrel); Assert.Equal(5001u, p.OwnGuid);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    [InlineData(2, true)]
    public async Task NonInstanceCountsCannotBeEquipped(uint count, bool changePart)
    {
        using var h = await FeatureHarness.CreateAsync("parts-count");
        var w = Weapon(h, 5001); var p = Part(h, 6001); (changePart ? p : w).Count = count;
        await Load(h, 5001, 6001);
        Assert.Equal(1, Reply(h)["nError"]!.GetValue<int>()); Assert.Null(w.Inlay); Assert.Equal(0u, p.OwnGuid);
    }

    [Fact]
    public async Task DuplicateGuidDoesNotSelectAnArbitraryItem()
    {
        using var h = await FeatureHarness.CreateAsync("parts-duplicate");
        var w = Weapon(h, 5001); Part(h, 6001); Part(h, 6001);
        await Load(h, 5001, 6001);
        Assert.Equal(1, Reply(h)["nError"]!.GetValue<int>()); Assert.Null(w.Inlay);
    }

    [Fact]
    public async Task StaleOwnerAndWrongSlotReferencesAreRepairedOnlyForSelectedPart()
    {
        using var h = await FeatureHarness.CreateAsync("parts-stale");
        var old = Weapon(h, 5001); var current = Weapon(h, 5002); var p = Part(h, 6001);
        old.Inlay = new() { Barrel = 6001, Ammo = 6001, Sight = 7001 };
        current.Inlay = new() { Grip = 6001 }; p.OwnGuid = 0;
        await Load(h, 5002, 6001);
        Assert.Equal(0u, old.Inlay.Barrel); Assert.Equal(0u, old.Inlay.Ammo); Assert.Equal(7001u, old.Inlay.Sight);
        Assert.Equal(6001u, current.Inlay.Barrel); Assert.Equal(0u, current.Inlay.Grip); Assert.Equal(5002u, p.OwnGuid);
    }

    [Fact]
    public async Task StaleReplacedPartLinkDoesNotClearItsActualOwnersRelationship()
    {
        using var h = await FeatureHarness.CreateAsync("parts-replaced-stale");
        var stale = Weapon(h, 5001); var actual = Weapon(h, 5002); var old = Part(h, 6001); var next = Part(h, 6002);
        stale.Inlay = new() { Barrel = 6001 }; actual.Inlay = new() { Barrel = 6001 }; old.OwnGuid = 5002;
        await Load(h, 5001, 6002);
        Assert.Equal(6002u, stale.Inlay.Barrel); Assert.Equal(5001u, next.OwnGuid);
        Assert.Equal(6001u, actual.Inlay.Barrel); Assert.Equal(5002u, old.OwnGuid);
    }

    [Fact]
    public async Task ConcurrentMovesRemainExclusiveAndMatchReloadedSave()
    {
        using var h = await FeatureHarness.CreateAsync("parts-concurrent");
        Weapon(h, 5001); Weapon(h, 5002); Part(h, 6001);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() => Load(h, (uint)(5001 + i % 2), 6001))));
        var saved = h.Module.Store.Load(h.Player.Account)!;
        foreach (var player in new[] { h.Player, saved })
        {
            var owner = Assert.Single(player.Items, i => i.Genre == 2 && i.Inlay?.Barrel == 6001);
            Assert.Equal(owner.Guid, player.Items.Single(i => i.Guid == 6001).OwnGuid);
        }
        Assert.Equal(h.Player.Items.Single(i => i.Guid == 6001).OwnGuid, saved.Items.Single(i => i.Guid == 6001).OwnGuid);
    }

    [Fact]
    public async Task DeletingLastPlanNameReturnsAnEmptyDictionaryAndPersistsIt()
    {
        using var h = await FeatureHarness.CreateAsync("parts-delete-name");
        await h.DispatchLuaCallAsync(348, "{\"id\":1,\"name\":\"A\"}");
        await h.DispatchLuaCallAsync(348, "{\"id\":1,\"name\":\"\"}");
        Assert.Empty(Reply(h));
        Assert.Empty(WeaponPartsFeature.LoadPlanNames(h.Module.Store.Load(h.Player.Account)!));
    }
}
