using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SssjServer.Core;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal sealed class WeaponPartInitialization(WeaponPartTable table)
{
    internal const string ExtraKey = "weaponPartInitialization";
    internal const string Policy = "local-uniform-three-attributes-one-affix-v1";
    internal Func<int, int>? DrawOverride { get; set; }
    internal WeaponPartTable Table => table;

    private static bool Blank(Item item) => item.Genre == 4 && item.Count == 1 && item.Guid > 0
        && item.Attrs.Count <= Item.AttrSlotCount && item.Attrs.All(a => a.AType == 0 && a.AValue == 0) && item.Skills.Count == 0;

    // Legacy pending records are not native fields. Never initialize over one, or guess
    // which instance a malformed pending record belongs to.
    internal static bool LegacyPending(Player player, uint guid)
    {
        if (!player.Extra.TryGetValue(WeaponPartsRefitFeature.ExtraKey, out var node)) return false;
        if (node is not JsonObject o || o["pending"] is not JsonArray pending) return true;
        foreach (var candidate in pending)
        {
            if (candidate is not JsonObject c || c["guid"] is not JsonValue value
                || !uint.TryParse(value.ToJsonString(), out uint id) || id == 0) return true;
            if (id == guid) return true;
        }
        return false;
    }

    internal WeaponPartData Generate(Player player, Item item, WeaponPartTable.Row row)
    {
        // This is an explicit LOCAL policy, not a recovered original server distribution.
        // Per-instance seed keeps previews/retries stable before the first successful save.
        string seed = $"{Policy}\n{player.Account.Length}:{player.Account}\n{item.Guid}\n{item.Detail}:{item.Particular}:{item.Level}\n{table.SourceHash}";
        var random = new Random(BinaryPrimitives.ReadInt32LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(seed))));
        int Draw(int maximum)
        {
            int value = DrawOverride is null ? random.Next(maximum) : DrawOverride(maximum);
            if (value < 0 || value >= maximum) throw new InvalidDataException("Part initialization draw outside its range");
            return value;
        }
        int Between(int min, int max) => checked((int)((long)min + Draw(checked(max - min + 1))));
        var attributes = row.Attributes.Select(a => new ItemAttr { AType = a.Type, AValue = Between(a.Minimum, a.Maximum) }).ToArray();
        int affix = row.NormalPool[Draw(row.NormalPool.Count)], point = Between(row.MinimumPoint, row.MaximumPoint);
        return new(attributes, Enumerable.Range(0, 3).Select(_ => new ItemAttr()).ToArray(),
            new[] { new WeaponPartAffix(affix, point, 0) }, Array.Empty<WeaponPartAffix>(), 0, 0, 0);
    }

    private static bool Marks(Player player, out JsonObject marks)
    {
        marks = new();
        if (!player.Extra.TryGetValue(ExtraKey, out var node)) return true;
        if (node is not JsonObject existing) return false;
        marks = (JsonObject)existing.DeepClone(); return true;
    }
    private JsonObject Mark() => new() { ["policy"] = Policy, ["sourceHash"] = table.SourceHash };

    internal bool InitializeReward(Player player, Item item)
    {
        if (!Blank(item) || LegacyPending(player, item.Guid) || table.Get(item) is not { } row || !Marks(player, out var marks)
            || marks.ContainsKey(item.Guid.ToString()) || player.Items.Count(i => i.Guid == item.Guid) != 1) return false;
        try
        {
            var fields = Generate(player, item, row).Encode();
            marks[item.Guid.ToString()] = Mark();
            item.Attrs = fields.Attributes; item.Skills = fields.Skills; player.Extra[ExtraKey] = marks;
            return true;
        }
        catch (Exception e) { Log.Warn($"Blank reward part initialization skipped: {e.Message}"); return false; }
    }

    internal void Prepare(Player player, PlayerStore store)
    {
        lock (player)
        {
            if (!Marks(player, out var marks)) return;
            var changes = new List<(Item Item, List<ItemAttr> OldAttributes, List<ItemSkill> OldSkills,
                List<ItemAttr> Attributes, List<ItemSkill> Skills)>();
            try
            {
                foreach (var item in player.Items.Where(Blank))
                {
                    if (LegacyPending(player, item.Guid) || table.Get(item) is not { } row || marks.ContainsKey(item.Guid.ToString())
                        || player.Items.Count(i => i.Guid == item.Guid) != 1) continue;
                    var fields = Generate(player, item, row).Encode();
                    changes.Add((item, item.Attrs, item.Skills, fields.Attributes, fields.Skills));
                    marks[item.Guid.ToString()] = Mark();
                }
            }
            catch (Exception e) { Log.Warn($"Blank part preparation left unchanged: {e.Message}"); return; }
            if (changes.Count == 0) return;
            bool existed = player.Extra.TryGetValue(ExtraKey, out var oldMarks);
            foreach (var c in changes) { c.Item.Attrs = c.Attributes; c.Item.Skills = c.Skills; }
            player.Extra[ExtraKey] = marks;
            try { store.SaveRequired(player); }
            catch (Exception e)
            {
                foreach (var c in changes) { c.Item.Attrs = c.OldAttributes; c.Item.Skills = c.OldSkills; }
                if (existed) player.Extra[ExtraKey] = oldMarks; else player.Extra.Remove(ExtraKey);
                Log.Warn($"Blank part initialization rolled back: {e.Message}");
            }
        }
    }
}
