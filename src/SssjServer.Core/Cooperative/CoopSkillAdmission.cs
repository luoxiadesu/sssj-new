namespace SssjServer.Core.Cooperative;

public sealed record CoopAllowedSkill(int SkillId, int Level);
// GirlIndex is an explicit trusted scene binding, not a girl ID or assumed formation slot.
public sealed record CoopSkillActor(ulong RoleId, byte PeerIndex, int GirlIndex,
    int MainSyncVersion, int MoveSyncVersion, IReadOnlyList<CoopAllowedSkill> Skills);
public sealed record CoopSkillRequest(Guid Id, ulong RoomId, ulong RoleId, byte PeerIndex, CoopSkillCommand Command);
public sealed record CoopSkillOutcome(CoopSkillResult Result, CoopSkillCooldown? Cooldown);

/// <summary>Explicit output backpressure; a trusted backend must retain its staged outcome and retry.</summary>
public sealed class CoopOutputBackpressureException(string message) : InvalidOperationException(message) { }
public sealed class CoopOutputPacketBudgetException(string message) : ArgumentException(message) { }

/// <summary>Under the room lock. Admission is not combat execution or cooldown validation.</summary>
internal sealed class CoopSkillAdmission
{
    internal const int MoveSkillId = 20068;
    internal const int MaxPending = 128;
    private sealed record Actor(ulong RoleId, Dictionary<int, int> Skills);
    private sealed class Pending(CoopSkillRequest request)
    {
        public readonly CoopSkillRequest Request = request;
        public CoopSkillOutcome? Outcome;
    }
    private readonly Dictionary<(byte Peer, int Girl), Actor> _actors = new();
    private readonly Dictionary<(byte Peer, int Girl, bool Move), int> _versions = new();
    private readonly Queue<Pending> _pending = new();

    public CoopSkillAdmission(IReadOnlyList<CoopSkillActor> actors, IReadOnlyList<CoopTransportTicket> tickets)
    {
        if (actors.Count is < 1 or > 9) throw new ArgumentException("Invalid skill actor count");
        foreach (var actor in actors)
        {
            if (actor.GirlIndex < 0 || !tickets.Any(t => t.Index == actor.PeerIndex && t.RoleId == actor.RoleId)
                || actor.Skills.Count is < 1 or > 16 || actor.Skills.Any(s => s.SkillId <= 0 || s.Level <= 0)
                || actor.Skills.Select(s => s.SkillId).Distinct().Count() != actor.Skills.Count
                || !_actors.TryAdd((actor.PeerIndex, actor.GirlIndex), new(actor.RoleId, actor.Skills.ToDictionary(s => s.SkillId, s => s.Level))))
                throw new ArgumentException("Invalid or duplicate trusted skill actor");
            _versions.Add((actor.PeerIndex, actor.GirlIndex, false), actor.MainSyncVersion);
            _versions.Add((actor.PeerIndex, actor.GirlIndex, true), actor.MoveSyncVersion);
        }
        if (tickets.Any(t => actors.Count(a => a.PeerIndex == t.Index) is < 1 or > 3))
            throw new ArgumentException("Every peer requires one to three bound actors");
    }

    private CoopSkillAdmission() { }
    public CoopSkillAdmission Copy()
    {
        var copy = new CoopSkillAdmission();
        foreach (var pair in _actors) copy._actors.Add(pair.Key, pair.Value);
        foreach (var pair in _versions) copy._versions.Add(pair.Key, pair.Value);
        foreach (var entry in _pending) copy._pending.Enqueue(entry);
        return copy;
    }

    public bool Admit(ulong roomId, ulong role, byte peer, CoopStatusPacket status)
    {
        foreach (var field in status.Fields.Where(f => f.Id == 7))
        {
            var commands = (CoopSkillCommandsValue)CoopActorFieldCodec.DecodeField(CoopActorGroup.Local, field).Value;
            foreach (var cmd in commands.Commands)
            {
                if (!_actors.TryGetValue((peer, cmd.GirlIndex), out var actor) || actor.RoleId != role
                    || !actor.Skills.TryGetValue(cmd.SkillId, out int level) || cmd.Level != level) return false;
                var key = (peer, cmd.GirlIndex, cmd.SkillId == MoveSkillId);
                // Signed native counter domains, with no wrap/reset inside this reservation.
                if (cmd.SyncVersion <= _versions[key]) continue;
                if (_pending.Count >= MaxPending) return false;
                _versions[key] = cmd.SyncVersion;
                _pending.Enqueue(new(new(Guid.NewGuid(), roomId, role, peer, cmd)));
            }
        }
        return true;
    }

    public CoopSkillRequest? Peek() => _pending.TryPeek(out var entry) ? entry.Request : null;
    public CoopSkillOutcome? Outcome => _pending.TryPeek(out var entry) ? entry.Outcome : null;
    public bool Stage(Guid id, CoopSkillOutcome outcome)
    {
        if (!_pending.TryPeek(out var entry) || entry.Request.Id != id) return false;
        var cmd = entry.Request.Command;
        var r = outcome.Result;
        if (r.SkillId != cmd.SkillId || r.Level != cmd.Level || r.GirlIndex != cmd.GirlIndex
            || outcome.Cooldown is { } cd && (cd.SkillId != cmd.SkillId || cd.GirlIndex != cmd.GirlIndex || cd.SyncVersion != cmd.SyncVersion))
            throw new ArgumentException("Outcome does not match admitted request");
        _ = EncodeOutcome(entry.Request, outcome, 1).Encode();
        if (entry.Outcome is not null && entry.Outcome != outcome)
            throw new InvalidOperationException("A staged skill outcome cannot be replaced");
        entry.Outcome = outcome;
        return true;
    }

    public static CoopStatusPacket EncodeOutcome(CoopSkillRequest request, CoopSkillOutcome outcome, uint version)
    {
        var fields = new List<CoopActorField> { new(6, version, new CoopSkillResultsValue(new[] { outcome.Result })) };
        if (outcome.Cooldown is { } cd) fields.Add(new(11, version, new CoopSkillCooldownsValue(new[] { cd })));
        return CoopActorFieldCodec.Encode(new(CoopActorGroup.Player, request.PeerIndex, fields));
    }

    public void Complete() => _pending.Dequeue();
    public void Clear() => _pending.Clear();
}
