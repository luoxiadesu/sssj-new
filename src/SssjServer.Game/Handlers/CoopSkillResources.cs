using SssjServer.Core.Cooperative;
using SssjServer.Game.Config;

namespace SssjServer.Game.Handlers;

internal sealed record CoopSkillResourceProfile(ulong RoleId, byte PeerIndex, int GirlIndex, int SkillId,
    int Level, float BaseCooldownSeconds, int MaximumCharges);

internal static class CoopSkillResourceProfiles
{
    // Caller supplies a trusted loadout snapshot; these are base values, before controller/effect modifiers.
    internal static IReadOnlyList<CoopSkillResourceProfile> Bind(IReadOnlyList<CoopSkillActor> actors, FightSkillTable table)
    {
        var profiles = new List<CoopSkillResourceProfile>();
        var keys = new HashSet<(byte, int, int)>();
        if (actors.Count is < 1 or > 9) throw new ArgumentException("Invalid actor count");
        foreach (var actor in actors)
        {
            if (actor.RoleId == 0 || actor.PeerIndex > 2 || actor.GirlIndex < 0 || actor.Skills.Count is < 1 or > 16)
                throw new ArgumentException("Invalid trusted skill binding");
            foreach (var skill in actor.Skills)
            {
                var config = table.Get(skill.SkillId) ?? throw new InvalidDataException("Allowed skill has no resource configuration");
                float seconds = config.BaseCooldownSeconds(skill.Level);
                if (skill.Level <= 0 || !float.IsFinite(seconds) || seconds < 0
                    || !keys.Add((actor.PeerIndex, actor.GirlIndex, skill.SkillId)))
                    throw new InvalidDataException("Invalid or duplicate skill resource profile");
                profiles.Add(new(actor.RoleId, actor.PeerIndex, actor.GirlIndex, skill.SkillId, skill.Level, seconds, config.MaximumCharges));
            }
        }
        return profiles.AsReadOnly();
    }
}

/// <summary>
/// Pure per-actor/skill sequential charge model. No caller mutation, successful cast, world commit or transport side effect.
/// Trusted evaluation must supply each use's effective duration after modifiers, not silently use base CD for all actors.
/// </summary>
internal sealed class CoopSkillChargeState
{
    // Local bound; original current table has at most 6 charges.
    private const int MaxCharges = 64;
    private readonly float[] _durations;
    private readonly float _rechargeBase;
    public int MaximumCharges { get; }
    public int Available { get; }
    public float ObservedTime { get; }
    public int PendingRecharges => _durations.Length;
    public float RechargeRemaining => _durations.Length == 0 ? 0 : Math.Max(0, _rechargeBase + _durations[0] - ObservedTime);

    private CoopSkillChargeState(int max, int available, float time, float rechargeBase, float[] durations)
    { MaximumCharges = max; Available = available; ObservedTime = time; _rechargeBase = rechargeBase; _durations = durations; }

    public static CoopSkillChargeState Full(int maximumCharges, float battleTime)
    {
        if (maximumCharges is < 1 or > MaxCharges || !float.IsFinite(battleTime) || battleTime < 0)
            throw new ArgumentException("Invalid charge count or battle time");
        return new(maximumCharges, maximumCharges, battleTime, battleTime, Array.Empty<float>());
    }

    public CoopSkillChargeState Advance(float battleTime)
    {
        if (!float.IsFinite(battleTime) || battleTime < ObservedTime) throw new ArgumentException("Battle time must be finite and monotonic");
        int consumed = 0; float start = _rechargeBase;
        var pending = new List<float>();
        // Native scans the entire list. A later shorter duration can mature before an earlier longer one.
        foreach (float duration in _durations)
        {
            if (battleTime >= start + duration) { start += duration; consumed++; }
            else pending.Add(duration);
        }
        return new(MaximumCharges, Math.Min(MaximumCharges, Available + consumed), battleTime, start, pending.ToArray());
    }

    public bool TryUse(float battleTime, float effectiveCooldownSeconds, out CoopSkillChargeState next)
    {
        if (!float.IsFinite(effectiveCooldownSeconds) || effectiveCooldownSeconds < 0)
            throw new ArgumentException("Effective cooldown must be finite and nonnegative");
        var current = Advance(battleTime);
        if (current.Available == 0) { next = current; return false; }
        float start = current.Available >= MaximumCharges ? battleTime : current._rechargeBase;
        float deadline = start;
        foreach (float duration in current._durations) deadline += duration;
        if (!float.IsFinite(deadline + effectiveCooldownSeconds)) throw new ArgumentException("Recharge deadline overflow");
        next = new(MaximumCharges, current.Available - 1, battleTime, start,
            current._durations.Append(effectiveCooldownSeconds).ToArray());
        return true;
    }

    // Native GetCurrCD: full multi-charge skills report base CD when their queue is empty.
    public CoopSkillCooldown ToNativeCooldown(int skillId, int girlIndex, int syncVersion, float baseCooldownSeconds)
    {
        if (skillId <= 0 || girlIndex < 0 || !float.IsFinite(baseCooldownSeconds) || baseCooldownSeconds < 0)
            throw new ArgumentException("Invalid native cooldown identity/base duration");
        float cd = _durations.Length > 0 ? RechargeRemaining : MaximumCharges > 1 ? baseCooldownSeconds : 0;
        return new(skillId, cd, Available, girlIndex, syncVersion);
    }
}
