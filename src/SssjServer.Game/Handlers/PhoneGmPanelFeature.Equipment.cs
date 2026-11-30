using System.Text.Json.Nodes;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

public sealed partial class PhoneGmPanelFeature
{
    private WeaponPartsRefitFeature PartsSystem() => _context.PartsRefit
        ?? throw new ArgumentException("缺少零件改造配置。");

    private static uint ReadGuid(JsonObject request, string key)
        => request[key] is JsonValue value && value.TryGetValue<uint>(out uint guid) ? guid : 0;

    private string RaiseFormationSkills(Player player, GmUnlockReport report, int formationId, int target)
    {
        if (target is < 1 or > 4) throw new ArgumentException("编队技能等级请输入 1 到 4。");
        var selected = FormationItems(player, formationId);
        foreach (var item in player.Items.Where(item => item.Count == 1 && selected.Contains(item.Guid)))
        {
            if (item.Genre == 1 && item.Particular != CardFeature.PldgeCardParticular)
            {
                var template = _context.CharacterCards.Get(item.Genre, item.Detail, item.Particular, item.Level);
                var next = item.Skills.ToList();
                foreach (int id in CardSkills.Ids(template))
                {
                    if (CardSkills.Level(item, id) >= target) continue;
                    int index = next.FindIndex(skill => skill.SkillId == (uint)id);
                    var skill = new ItemSkill { SkillId = (uint)id, SkillLevel = (uint)target,
                        SkillType = index >= 0 ? next[index].SkillType : 0 };
                    if (index < 0) next.Add(skill); else next[index] = skill;
                    report.NoteItem(item);
                }
                if (report.ChangedItems.Contains(item)) item.Skills = next;
            }
            else if (item.Genre == 2 && _weapons.Find(item.Detail, item.Particular, item.Level) is { } weapon)
            {
                int cap = _weapons.BreakNumFor(weapon.Rarity) + 1;
                if (ChangeWeaponFixedSkill(item, weapon, Math.Min(cap, target), onlyRaise: true))
                    report.NoteItem(item);
            }
        }
        return $"已提升 {report.ChangedItems.Count} 件编队装备的技能。随机词条、模块和誓约卡保留。";
    }

    private static bool ChangeWeaponFixedSkill(Item item, WeaponTable.WeaponRow template, int target, bool onlyRaise)
    {
        int id = template.PassiveSkill1;
        if (target == 0 || id <= 0) return false;
        var next = item.Skills.ToList();
        int index = next.FindIndex(skill => skill.SkillType == WeaponTable.SkillTypePassive);
        if (index >= 0 && next[index].SkillId != (uint)id)
            return false;
        if (index >= 0 && (next[index].SkillLevel == target || onlyRaise && next[index].SkillLevel > target))
            return false;
        var replacement = new ItemSkill { SkillId = (uint)id, SkillLevel = (uint)target, SkillType = WeaponTable.SkillTypePassive };
        if (index >= 0) next[index] = replacement; else next.Add(replacement);
        item.Skills = next;
        return true;
    }

    private string TuneWeapon(Player player, GmUnlockReport report, uint guid, int level, int fixedSkill, int randomOne, int randomTwo)
    {
        if (guid == 0 || player.GetItem(guid) is not { Genre: 2, Count: 1 } item ||
            _weapons.Find(item.Detail, item.Particular, item.Level) is not { } weapon)
            throw new ArgumentException("没有找到已拥有的武器。");
        int cap = _weapons.MaxLevel(weapon.Rarity, (int)item.BreakLevel);
        int skillCap = _weapons.BreakNumFor(weapon.Rarity) + 1;
        if (level < 0 || level > cap || fixedSkill < 0 || fixedSkill > skillCap || randomOne is < 0 or > 10 || randomTwo is < 0 or > 10)
            throw new ArgumentException($"此武器等级范围为 1–{cap}，固定被动等级为 1–{skillCap}，校准词条等级为 1–10；0 保持原值。");
        var passive = item.Skills.Where(skill => skill.SkillType == WeaponTable.SkillTypePassive).ToArray();
        if (fixedSkill > 0 && (weapon.PassiveSkill1 <= 0 || passive.Length > 0 && passive[0].SkillId != (uint)weapon.PassiveSkill1))
            throw new ArgumentException("这件武器没有可修改的固定被动技能。");
        int prefix = Math.Max(1, new[] { weapon.PassiveSkill1, weapon.PassiveSkill2 }.Count(id => id > 0));
        if (randomOne != 0 || randomTwo != 0)
        {
            var pair = passive.Skip(prefix).ToArray();
            if (pair.Length != 2 || !pair.Select(s => (int)s.SkillId).SequenceEqual(WeaponFeature.LocalCalibrationIds) ||
                pair.Any(skill => skill.SkillLevel is < 1 or > 10) ||
                item.Skills.Any(skill => skill.SkillType == WeaponTable.SkillTypeRecast))
                throw new ArgumentException("请先在原校准界面确认两条单机校准词条，再修改它们的等级。");
        }
        if (level > 0 && item.EnhanceLevel != level)
        {
            item.EnhanceLevel = (uint)level;
            item.EnhanceExp = 0;
        }
        ChangeWeaponFixedSkill(item, weapon, fixedSkill, onlyRaise: false);
        if (randomOne != 0 || randomTwo != 0)
        {
            var next = item.Skills.ToList();
            int[] slots = next.Select((skill, index) => (skill, index)).Where(entry => entry.skill.SkillType == WeaponTable.SkillTypePassive)
                .Skip(prefix).Select(entry => entry.index).ToArray();
            foreach (var (index, value) in new[] { (slots[0], randomOne), (slots[1], randomTwo) })
                if (value != 0) next[index] = new ItemSkill { SkillId = next[index].SkillId, SkillLevel = (uint)value, SkillType = next[index].SkillType };
            item.Skills = next;
        }
        report.NoteItem(item);
        return "武器设置已保存。重新打开武器详情可查看。";
    }

    private string SendCustomTestMail(Player player, JsonObject request, out MailEntry mail)
    {
        string title = MailText("title", 48), body = MailText("body", 300);
        var items = new List<int[]>();
        var keys = new HashSet<(int, int, int, int)>();
        if (request["attachments"] is not null)
        {
            if (request["attachments"] is not JsonValue text || !text.TryGetValue<string>(out var raw) || raw.Length > 256)
                throw new ArgumentException("请填写有效的邮件附件。");
            var groups = raw.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (groups.Length > 5) throw new ArgumentException("每封邮件最多附带 5 种普通道具。");
            foreach (string group in groups)
            {
                string[] fields = group.Split([' ', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 5) throw new ArgumentException("每种附件需要填写四段道具编号和数量。");
                int[] tuple = fields.Select(field => int.TryParse(field, out int value) && value >= 0 ? value : -1).ToArray();
                var temp = new JsonObject { ["genre"] = tuple[0], ["detail"] = tuple[1], ["particular"] = tuple[2], ["rank"] = tuple[3] };
                ReadStackTemplate(temp, tuple[4]);
                if (tuple[4] > 99 || !keys.Add((tuple[0], tuple[1], tuple[2], tuple[3])))
                    throw new ArgumentException("附件不能重复，每种数量为 1 到 99。");
                items.Add(tuple);
            }
        }
        return SaveTestMail(player, title, body, items, out mail);

        string MailText(string key, int max)
        {
            string? value = request[key] is JsonValue field && field.TryGetValue<string>(out var entered) ? entered.Trim() : null;
            if (string.IsNullOrEmpty(value) || value.Length > max || value.Contains('<') || value.Contains('>') ||
                value.Contains("SrvMail", StringComparison.Ordinal) ||
                value.Any(ch => char.IsControl(ch) && ch != '\n'))
                throw new ArgumentException($"请填写有效的{(key == "title" ? "主题" : "正文")}，且不超过 {max} 字。");
            return value;
        }
    }
}
