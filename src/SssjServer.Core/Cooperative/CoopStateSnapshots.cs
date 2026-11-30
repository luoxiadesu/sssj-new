namespace SssjServer.Core.Cooperative;

/// <summary>Trusted backend output only. This stores opaque native fields, not combat rules or client inputs.</summary>
internal sealed class CoopStateSnapshots
{
    internal const int MaxEntities = 256;
    internal const int MaxBytes = 1024 * 1024;
    private readonly Dictionary<int, CoopStatusPacket> _states = new();
    private readonly Dictionary<int, CoopSkillRetention> _skills = new();
    private int _bytes;

    public uint NextVersion(int statusId)
    {
        uint current = _states.TryGetValue(statusId, out var state) ? state.Fields.Max(f => f.Version) : 0;
        if (current == uint.MaxValue) throw new InvalidOperationException("Cooperative entity version exhausted");
        return current + 1;
    }

    public void Maintain(IReadOnlyDictionary<int, uint> acknowledged, DateTimeOffset now)
    {
        foreach (var pair in _skills)
        {
            int before = pair.Value.StorageBytes;
            pair.Value.Prune(acknowledged.GetValueOrDefault(pair.Key));
            _bytes += pair.Value.StorageBytes - before;
        }
        if (_skills.Values.Any(s => s.HasExpired(now))) throw new CoopSkillHistoryExpiredException();
    }

    public void Publish(CoopStatusPacket update, DateTimeOffset now)
    {
        // Round-trip validates wire bounds and takes ownership of caller buffers.
        var owned = CoopStatusPacket.Decode(update.Encode());
        if (owned.Group == 1 || owned.Fields.Count == 0 || owned.Fields.Any(f => f.Version == 0))
            throw new ArgumentException("Backend output must contain versioned authoritative fields");
        _states.TryGetValue(owned.StatusId, out var previous);
        uint version = previous?.Fields.Max(f => f.Version) ?? 0;
        if (owned.Fields.Any(f => f.Version <= version))
            throw new ArgumentException("Backend versions must advance the entity watermark");
        _skills.TryGetValue(owned.StatusId, out var previousSkills);
        var skills = previousSkills?.Copy() ?? new CoopSkillRetention();
        foreach (var field in owned.Fields.Where(f => owned.Group == 2 && f.Id is 6 or 11))
            skills.Apply(field, now);
        var fields = previous?.Fields.ToDictionary(f => f.Id) ?? new Dictionary<byte, CoopStatusField>();
        foreach (var field in owned.Fields) fields[field.Id] = field;
        var merged = owned with { Fields = Array.AsReadOnly(fields.Values.OrderBy(f => f.Id).ToArray()) };
        // Validate the largest possible resend before committing any part of this update.
        var resend = ForRecipient(merged, skills, 0);
        long size = 6L + resend.Fields.Sum(f => 7L + f.Data.Length);
        if (size > 60000) throw new CoopOutputPacketBudgetException("Cooperative snapshot exceeds datagram budget");
        int nextBytes = _bytes - (previous?.Encode().Length ?? 0) - (previousSkills?.StorageBytes ?? 0)
            + merged.Encode().Length + skills.StorageBytes;
        if (previous is null && _states.Count >= MaxEntities || nextBytes > MaxBytes)
            throw new CoopOutputBackpressureException("Cooperative state snapshot limit exceeded");
        _states[owned.StatusId] = merged;
        _skills[owned.StatusId] = skills;
        _bytes = nextBytes;
    }

    public IEnumerable<CoopStatusPacket> Pending(IReadOnlyDictionary<int, uint> acknowledged)
    {
        foreach (var state in _states.Values.OrderBy(s => s.StatusId))
        {
            uint version = acknowledged.GetValueOrDefault(state.StatusId);
            var fields = state.Fields.Where(f => f.Version > version).ToArray();
            if (fields.Length > 0) yield return ForRecipient(state with { Fields = Array.AsReadOnly(fields) }, _skills[state.StatusId], version);
        }
    }

    private static CoopStatusPacket ForRecipient(CoopStatusPacket state, CoopSkillRetention skills, uint version)
        => state with { Fields = Array.AsReadOnly(state.Fields.Select(f => state.Group == 2 && f.Id is 6 or 11
            ? skills.Pending(f, version) : f).ToArray()) };
}
