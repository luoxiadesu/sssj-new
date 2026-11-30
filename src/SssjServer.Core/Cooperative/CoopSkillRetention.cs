namespace SssjServer.Core.Cooperative;

/// <summary>Room-local output history. The room lock owns all access; no combat is executed here.</summary>
internal sealed class CoopSkillRetention
{
    // Local defensive policy, not a recovered original-server timer.
    internal static readonly TimeSpan MaxUnacknowledgedAge = TimeSpan.FromSeconds(30);
    private sealed record Result(uint Version, DateTimeOffset Created, CoopSkillResult Value);
    private sealed record Cooldown(uint Version, CoopSkillCooldown Value);
    private readonly List<Result> _results = new();
    private readonly Dictionary<int, Cooldown> _cooldowns = new();
    public int StorageBytes => _results.Count * 64 + _cooldowns.Count * 48;

    public CoopSkillRetention Copy()
    {
        var copy = new CoopSkillRetention();
        copy._results.AddRange(_results);
        foreach (var pair in _cooldowns) copy._cooldowns.Add(pair.Key, pair.Value);
        return copy;
    }

    public void Prune(uint acknowledged)
    {
        _results.RemoveAll(r => r.Version <= acknowledged);
        foreach (var key in _cooldowns.Where(p => p.Value.Version <= acknowledged).Select(p => p.Key).ToArray())
            _cooldowns.Remove(key);
    }

    public bool HasExpired(DateTimeOffset now) => _results.Any(r => now - r.Created >= MaxUnacknowledgedAge);

    public void Apply(CoopStatusField field, DateTimeOffset now)
    {
        var value = CoopActorFieldCodec.DecodeField(CoopActorGroup.Player, field).Value;
        switch (value)
        {
            case CoopSkillResultsValue results:
                if (_results.Count + results.Results.Count > CoopActorFieldCodec.MaxSkillEntries)
                    throw new CoopOutputBackpressureException("Unacknowledged cooperative skill results are full; retry after acknowledgements");
                _results.AddRange(results.Results.Select(r => new Result(field.Version, now, r)));
                break;
            case CoopSkillCooldownsValue cooldowns:
                foreach (var cd in cooldowns.Cooldowns) _cooldowns[cd.SkillId] = new(field.Version, cd);
                if (_cooldowns.Count > CoopActorFieldCodec.MaxSkillEntries)
                    throw new CoopOutputBackpressureException("Cooperative cooldown key limit exceeded");
                break;
        }
    }

    public CoopStatusField Pending(CoopStatusField latest, uint acknowledged)
    {
        CoopActorValue value = latest.Id == 6
            ? new CoopSkillResultsValue(_results.Where(r => r.Version > acknowledged).Select(r => r.Value))
            : new CoopSkillCooldownsValue(_cooldowns.Values.Where(c => c.Version > acknowledged)
                .OrderBy(c => c.Value.SkillId).Select(c => c.Value));
        return CoopActorFieldCodec.EncodeField(CoopActorGroup.Player, new(latest.Id, latest.Version, value));
    }
}

internal sealed class CoopSkillHistoryExpiredException : InvalidOperationException
{
    public CoopSkillHistoryExpiredException() : base("Unacknowledged cooperative skill results expired; room must be interrupted") { }
}
