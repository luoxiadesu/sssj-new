using System.Text.Json;
using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;
using SssjServer.Protocol;
using SssjServer.Protocol.GsProto;

namespace SssjServer.Game.Handlers;

internal sealed class EleventhTowerPet
{
    private const int Group = 30;
    private readonly int _tower;
    private int GuidTask => _tower;
    private int Template => _tower switch { 3 => 1, 7 => 2, _ => 3 };
    private int DefaultGuid => _tower == 11 ? 110011 : 110000 + _tower;
    private string Key => $"tower{_tower}Pet";
    private int TaskGroup => _tower == 11 ? 64 : 9;
    private int Offset => _tower switch { 3 => 3000, 7 => 3500, _ => 7000 };
    private readonly GameFeatureContext _ctx;
    private readonly Dictionary<int, (int Exp, int Points)> _levels = new();
    private readonly Dictionary<int, Dictionary<int, int>> _skills = new();
    private readonly Dictionary<int, int[]> _bonuses = new();
    private readonly List<(uint Detail, uint Particular, uint Level, int Exp)> _foods = new();
    private readonly Dictionary<int, int> _weaponLevels = new();

    private sealed record State(int Level, int Exp, int Points, Dictionary<int, int> Skills, int Weapon = 1);

    internal EleventhTowerPet(GameFeatureContext ctx, string directory, int tower)
    {
        _ctx = ctx;
        _tower = tower;
        var pet = SettingTable.Load(Path.Combine(directory, "PetConfig.txt"));
        var levels = SettingTable.Load(Path.Combine(directory, "PetUpgradeConfig.txt"));
        var skills = SettingTable.Load(Path.Combine(directory, "PetSkillUpgradeConfig.txt"));
        if (pet is null || levels is null || skills is null) return;
        var config = pet.Rows.FirstOrDefault(row => pet.Int(row, "Id") == Template);
        if (config is null) return;
        int weaponIndex = 0;
        foreach (var weapon in TwentyFirstTowerTable.ParseLevelAwards(pet.Str(config, "WeaponList"), 3))
            if (weapon.Length >= 5) _weaponLevels[++weaponIndex] = weapon[4];
        var ids = TwentyFirstTowerTable.Numbers(pet.Str(config, "SkillList")).ToHashSet();
        foreach (var row in levels.Rows.Where(row => levels.Int(row, "Id") == Template))
            _levels[levels.Int(row, "Level")] = (levels.Int(row, "UpgradeExp"), levels.Int(row, "Points"));
        foreach (var row in skills.Rows.Where(row => ids.Contains(skills.Int(row, "Id"))))
        {
            int skill = skills.Int(row, "Id");
            if (!_skills.TryGetValue(skill, out var costs)) _skills[skill] = costs = new();
            costs[skills.Int(row, "level")] = skills.Int(row, "UpgradeCost");
        }
        string foods = System.Text.RegularExpressions.Regex.Replace(pet.Str(config, "UpgradeItem"), @"(?<=\d)\s*,\s*(?=\d)", "],[");
        foreach (var food in ChapterTable.ParseTuples(foods))
            if (food.Length == 4 && food[0] == 7 && int.TryParse(ctx.ItemTemplates.Get(7, (uint)food[1],
                (uint)food[2], (uint)food[3])?.ExtParam1, out int exp) && exp > 0)
                _foods.Add(((uint)food[1], (uint)food[2], (uint)food[3], exp));
        var buffs = SettingTable.Load(Path.Combine(directory, "BuffConfig.txt"));
        if (buffs is not null)
            foreach (var row in buffs.Rows.Where(row => buffs.Int(row, "Id") == BonusBase || buffs.Int(row, "Id") == BonusBase + 1))
                _bonuses[buffs.Int(row, "Id") - BonusBase + 4] = TwentyFirstTowerTable.Numbers(buffs.Str(row, "Value1")).Skip(4).ToArray();
        ctx.OnPlayerLogin(OnLogin);
    }

    private void OnLogin(ClientSession session, Player player)
    {
        lock (player)
        {
            if (player.GetTask(TaskGroup, Offset + 101) > 0 && Read(player) is null)
            {
                using var mutation = new ActivityMutation(player);
                var changes = new List<KeyValuePair<uint, int>>();
                EnsureUnlocked(player, changes);
                if (changes.Count > 0 && Save(player, mutation))
                    GameNotify.PushTaskValues(session, changes);
            }
            Push(session, player);
        }
    }

    internal void EnsureUnlocked(Player player, List<KeyValuePair<uint, int>> changes)
    {
        if (player.GetTask(TaskGroup, Offset + 101) <= 0 || _levels.Count == 0) return;
        if (player.GetTask(Group, GuidTask) <= 0)
            EarlierTowerMissions.Write(player, changes, Group, GuidTask, DefaultGuid);
        if (Read(player) is null)
            Store(player, new State(1, 0, 0, _skills.ToDictionary(pair => pair.Key,
                pair => pair.Value.GetValueOrDefault(0) == 0 ? 1 : 0)), changes);
    }

    private State? Read(Player player)
    {
        try { return player.Extra.GetValueOrDefault(Key)?.Deserialize<State>(); }
        catch (JsonException) { return null; }
    }

    private void Store(Player player, State state, List<KeyValuePair<uint, int>> changes)
    {
        player.Extra[Key] = JsonSerializer.SerializeToNode(state);
        EarlierTowerMissions.Write(player, changes, TaskGroup, Offset + 490, state.Level);
    }

    private int BonusBase => _tower switch { 3 => 9, 7 => 35, _ => 89 };
    private int BonusSkill(int skill) => (_tower switch { 3 => 0, 7 => 20, _ => 40 }) + skill;

    internal int Bonus(Player player, int skill)
    {
        if (Read(player) is not { } state || !_bonuses.TryGetValue(skill, out var bonuses)) return 0;
        return bonuses.ElementAtOrDefault(state.Skills.GetValueOrDefault(BonusSkill(skill)) - 1);
    }

    internal void Push(ClientSession session, Player player)
    {
        int guid = player.GetTask(Group, GuidTask);
        if (guid <= 0 || Read(player) is not { } state) return;
        var pet = new PetInfo
        {
            Petunique = (uint)guid, Templateid = (uint)Template, Level = (uint)state.Level, Exp = (uint)state.Exp,
            Talentpoint = (uint)state.Points, Weaponstatus = Math.Max(1, state.Weapon),
        };
        foreach (var (id, level) in state.Skills)
            pet.Skilllist.Add(new MiniSkill { Skillid = (uint)id, Skilllevel = (uint)level, Skilltype = 0 });
        var notification = new PetUpdateNtf();
        notification.Pets.Add(pet);
        session.Push(Pf.PetUpdateNtf, notification);
    }

    internal Task AddExp(ClientSession session, int cmd, JsonNode? request)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        lock (player)
        {
            if (!IsOwned(player, request) || Read(player) is not { } state) return Reply(session, cmd, new { isok = 6 });
            int maximum = _levels.Keys.Max();
            if (state.Level >= maximum) return Reply(session, cmd, new { isok = 5 });
            using var mutation = new ActivityMutation(player);
            var updated = new List<Item>();
            var removed = new List<Item>();
            long need = Enumerable.Range(state.Level, maximum - state.Level).Sum(level => (long)_levels[level].Exp) - state.Exp;
            long gained = 0;
            foreach (var food in _foods)
                foreach (var item in player.Items.Where(item => item.Genre == 7 && item.Detail == food.Detail &&
                    item.Particular == food.Particular && item.Level == food.Level && item.Count > 0).ToArray())
                {
                    long count = Math.Min(item.Count, (Math.Max(0, need - gained) + food.Exp - 1) / food.Exp);
                    if (count == 0) break;
                    gained += count * food.Exp;
                    item.Count -= (uint)count;
                    if (item.Count == 0) { player.Items.Remove(item); removed.Add(item); }
                    else updated.Add(item);
                }
            if (gained == 0) return Reply(session, cmd, new { isok = 6 });
            int level = state.Level, points = state.Points;
            long exp = state.Exp + gained;
            while (level < maximum && exp >= _levels[level].Exp)
            {
                exp -= _levels[level].Exp;
                points += _levels[level].Points;
                level++;
            }
            state = state with { Level = level, Points = points, Exp = level == maximum ? 0 : (int)exp };
            var changes = new List<KeyValuePair<uint, int>>();
            Store(player, state, changes);
            EarlierTowerMissions.Sync(player, _ctx, 11, changes);
            if (!Save(player, mutation)) return Reply(session, cmd, new { isok = 6 });
            GameNotify.PushItems(session, updated);
            GameNotify.PushItemsRemoved(session, removed);
            GameNotify.PushTaskValues(session, changes);
            Push(session, player);
            return Reply(session, cmd, new { isok = 1, Level = state.Level, Exp = state.Exp, TalentPoint = state.Points });
        }
    }

    internal Task UpgradeSkill(ClientSession session, int cmd, JsonNode? request)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        lock (player)
        {
            if (!IsOwned(player, request) || Read(player) is not { } state ||
                !int.TryParse((request as JsonObject)?["skillID"]?.ToString(), out int skill)
                || !_skills.TryGetValue(skill, out var costs)) return Reply(session, cmd, new { isok = 6 });
            int level = state.Skills.GetValueOrDefault(skill);
            if (!costs.TryGetValue(level, out int cost) || !costs.ContainsKey(level + 1))
                return Reply(session, cmd, new { isok = 4 });
            if (state.Points < cost) return Reply(session, cmd, new { isok = 3 });
            using var mutation = new ActivityMutation(player);
            state.Skills[skill] = ++level;
            state = state with { Points = state.Points - cost };
            Store(player, state, []);
            if (!Save(player, mutation)) return Reply(session, cmd, new { isok = 6 });
            Reply(session, cmd, new { isok = 1, skillID = skill, skilllevel = level, TalentPoint = state.Points });
            Push(session, player);
            return Task.CompletedTask;
        }
    }

    internal bool IsOwned(Player player, JsonNode? request) => player.GetTask(Group, GuidTask) is > 0 and var owned
        && (request as JsonObject)?["petID"]?.ToString() == owned.ToString();

    internal Task ChangeWeapon(ClientSession session, int cmd, JsonObject request)
    {
        if (session.Tag is not Player player) return Task.CompletedTask;
        lock (player)
        {
            if (!IsOwned(player, request) || Read(player) is not { } state ||
                !int.TryParse(request["index"]?.ToString(), out int index) || !_weaponLevels.TryGetValue(index, out int minimum))
                return Reply(session, cmd, new { isok = 6 });
            if (state.Level < minimum) return Reply(session, cmd, new { isok = 2, unlockLv = minimum });
            using var mutation = new ActivityMutation(player);
            Store(player, state with { Weapon = index }, []);
            if (!Save(player, mutation)) return Reply(session, cmd, new { isok = 6 });
            Push(session, player);
            return Reply(session, cmd, new { isok = 1, weapon = index });
        }
    }

    private bool Save(Player player, ActivityMutation mutation)
    {
        try { _ctx.Store.SaveRequired(player); mutation.Commit(); return true; }
        catch (Exception ex) { Log.Warn($"[tower{_tower}] Could not save companion progress: {ex.Message}"); return false; }
    }

    private Task Reply(ClientSession session, int cmd, object reply)
    {
        _ctx.LuaCalls.CallClient(session, cmd, reply);
        return Task.CompletedTask;
    }
}
