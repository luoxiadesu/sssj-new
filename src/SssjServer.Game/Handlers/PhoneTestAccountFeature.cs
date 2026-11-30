using System.Text.Json.Nodes;
using SssjServer.Game;
using SssjServer.Game.Config;
using SssjServer.Core;

namespace SssjServer.Game.Handlers;

// Compiled into the phone's Game assembly only; never part of the desktop release.
public sealed class PhoneTestAccountFeature : IGameFeature
{
    internal const string Marker = "phoneTestProfile20261029_3";
    internal const string ModuleStockMarker = "phoneModuleStock20261104";
    private const int ModulesPerTemplate = 10;
    public string Name => "手机全内容账号增量补齐";
    public void Install(GameFeatureContext ctx)
    {
        if (ctx.Options.ServerName != "手机单机" || !ctx.Options.GmFullUnlock) return;
        var weapons = LoadWeapons(ctx.Options.SettingDirectory);
        int max = CafeTable.Load(ctx.Options.SettingDirectory).MaxCafeLevel;
        if (weapons.Count == 0 || max <= 1) throw new InvalidDataException("手机测试账号配置缺失");
        var collections = new PhoneCollectionUnlock(ctx.Options.SettingDirectory);
        var moduleTemplates = RuneTable.Load(ctx.Options.SettingDirectory).Templates;
        ctx.OnPlayerPrepare((session, player) => {
            if (player.Account != "offline-test" || !ctx.GmUnlock.IsGmAccount(player.Account)) return;
            lock (player)
            {
                ApplyMainStory(player, ctx.GmUnlock, ctx.Store.SaveRequired);
                ApplyModuleStock(player, moduleTemplates, ctx.Store.SaveRequired);
                Apply(player, weapons, max, ctx.Store.SaveRequired);
                collections.Apply(player, checked((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds()), ctx.Store.SaveRequired);
            }
        });
    }

    internal static bool ApplyModuleStock(Player player, IReadOnlyCollection<RuneRow> templates, Action<Player> persist)
    {
        if (player.Account != "offline-test" || player.Extra.ContainsKey(ModuleStockMarker)) return false;
        if (templates.Count == 0) throw new InvalidDataException("模块模板配置缺失");

        var owned = player.Items.Where(i => i.Genre == RuneTable.RuneGenre && i.Count > 0)
            .GroupBy(i => ((int)i.Genre, (int)i.Detail, (int)i.Particular, (int)i.Level))
            .ToDictionary(g => g.Key, g => g.Count());
        var grants = templates.Select(r => (Template: r,
            Count: ModulesPerTemplate - owned.GetValueOrDefault((r.G, r.D, r.P, r.L))))
            .Where(grant => grant.Count > 0).ToArray();
        int count = grants.Sum(grant => grant.Count);
        if (count > 0 && (player.NextGuid == 0 || (ulong)player.NextGuid + (uint)count > uint.MaxValue ||
            player.Items.Any(i => i.Guid >= player.NextGuid)))
            throw new InvalidDataException("模块实例编号无效");

        int oldCount = player.Items.Count;
        uint oldGuid = player.NextGuid;
        try
        {
            foreach (var (template, missing) in grants)
                for (int i = 0; i < missing; i++)
                    player.AddItem((uint)template.G, (uint)template.D, (uint)template.P, (uint)template.L, 1);
            player.Extra[ModuleStockMarker] = 1;
            persist(player);
            return true;
        }
        catch
        {
            player.Items.RemoveRange(oldCount, player.Items.Count - oldCount);
            player.NextGuid = oldGuid;
            player.Extra.Remove(ModuleStockMarker);
            throw;
        }
    }

    private static void ApplyMainStory(Player player, GmUnlock unlock, Action<Player> persist)
    {
        var previous = new Dictionary<uint, int>(player.Levels);
        if (unlock.ApplyLevels(player, mainStoryOnly: true).ChangedLevels.Count == 0) return;
        try
        {
            persist(player);
        }
        catch
        {
            player.Levels.Clear();
            foreach (var (id, value) in previous) player.Levels.Add(id, value);
            throw;
        }
    }

    internal static List<WeaponTable.WeaponRow> LoadWeapons(string directory)
    {
        var source = SettingTable.LoadAuto(Path.Combine(directory, "Weapon.txt"), "Detail")
            ?? throw new InvalidDataException("Weapon.txt 缺失");
        var table = WeaponTable.Load(directory);
        return source.Rows.Where(r => source.Int(r,"Genre") == 2)
            .Select(r => table.Find((uint)source.Int(r,"Detail"), (uint)source.Int(r,"Particular"), (uint)source.Int(r,"Level")))
            .Where(r => r != null).Cast<WeaponTable.WeaponRow>().DistinctBy(r => (r.D,r.P,r.L)).ToList();
    }

    internal static bool Apply(Player player, IReadOnlyList<WeaponTable.WeaponRow> weapons, int max, Action<Player> persist)
    {
        if (player.Account != "offline-test" || player.Extra.ContainsKey(Marker)) return false;
        var owned = player.Items.Where(i => i.Genre == 2 && i.Count > 0).Select(i => (i.Detail,i.Particular,i.Level)).ToHashSet();
        var missing = weapons.Where(w => !owned.Contains((w.D,w.P,w.L))).ToArray();
        if (player.NextGuid == 0 || (ulong)player.NextGuid + (uint)missing.Length > uint.MaxValue ||
            missing.Length > 0 && player.Items.Any(i => i.Guid >= player.NextGuid))
            throw new InvalidDataException("装备编号无效");
        bool hadCafe = player.Extra.TryGetValue(CafeFeature.ExtraKey, out var oldCafe);
        if (oldCafe != null && oldCafe is not JsonObject) throw new InvalidDataException("咖啡馆存档无效");
        var cafe = oldCafe?.DeepClone() as JsonObject ?? new JsonObject();
        cafe["level"] = max;
        uint task = Player.ComposeTaskId(CafeFeature.LevelTaskGroup, CafeFeature.LevelTaskId);
        bool hadTask = player.Tasks.TryGetValue(task,out int oldTask);
        int oldCount = player.Items.Count; uint oldGuid = player.NextGuid;
        try {
            foreach(var w in missing) {
                var item = player.AddItem(2,w.D,w.P,w.L,1);
                item.Inlay = new WeaponInlay();
                void Skill(int id,int type) { if(id>0) item.Skills.Add(new ItemSkill{SkillId=(uint)id,SkillLevel=1,SkillType=type}); }
                Skill(w.BaseSkill,1); Skill(w.PassiveSkill1,2); Skill(w.PassiveSkill2,2);
            }
            player.Extra[CafeFeature.ExtraKey] = cafe;
            player.SetTask(CafeFeature.LevelTaskGroup,CafeFeature.LevelTaskId,max);
            player.Extra[Marker] = 1;
            persist(player);
            return true;
        } catch {
            player.Items.RemoveRange(oldCount,player.Items.Count-oldCount); player.NextGuid=oldGuid;
            if(hadCafe) player.Extra[CafeFeature.ExtraKey]=oldCafe; else player.Extra.Remove(CafeFeature.ExtraKey);
            if(hadTask) player.Tasks[task]=oldTask; else player.Tasks.Remove(task);
            player.Extra.Remove(Marker);
            throw;
        }
    }
}
