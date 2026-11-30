namespace SssjServer.Core.Cooperative;

public sealed partial class CoopTransportRooms
{
    /// <summary>Trusted scene backend only, once before loading. No automatic lobby/game registration.</summary>
    public void ConfigureSkillAdmission(ulong roomId, IReadOnlyList<CoopSkillActor> actors)
    {
        lock (_sync)
        {
            Sweep();
            if (!_rooms.TryGetValue(roomId, out var room) || room.LoadingPermitted
                || Phase(room) == CoopLoadingPhase.Interrupted || room.SkillAdmission is not null)
                throw new InvalidOperationException("Skill admission must be configured once before loading");
            room.SkillAdmission = new(actors, room.Peers.Select(p => p.Ticket).ToArray());
        }
    }

    /// <summary>Peek without consuming. It remains pending until the staged outcome publishes successfully.</summary>
    public CoopSkillRequest? PeekSkillRequest(ulong roomId)
    {
        lock (_sync)
        {
            Sweep();
            return _rooms.TryGetValue(roomId, out var room) && Phase(room) == CoopLoadingPhase.Loaded
                ? room.SkillAdmission?.Peek() : null;
        }
    }

    /// <summary>Trusted simulation output only. Staging does not publish or imply the skill executed.</summary>
    public bool StageSkillOutcome(ulong roomId, Guid requestId, CoopSkillOutcome outcome)
    {
        lock (_sync)
        {
            Sweep();
            return _rooms.TryGetValue(roomId, out var room) && Phase(room) == CoopLoadingPhase.Loaded
                && room.SkillAdmission is { } admission && admission.Stage(requestId, outcome);
        }
    }

    /// <summary>Retries the same staged output after backpressure, without running an evaluator again.</summary>
    public bool FlushSkillOutcome(ulong roomId)
    {
        lock (_sync)
        {
            Sweep();
            if (!_rooms.TryGetValue(roomId, out var room) || Phase(room) != CoopLoadingPhase.Loaded
                || room.SkillAdmission?.Peek() is not { } request || room.SkillAdmission.Outcome is not { } outcome) return false;
            int statusId = (2 << 26) | request.PeerIndex;
            var packet = CoopSkillAdmission.EncodeOutcome(request, outcome, room.States.NextVersion(statusId));
            try { room.States.Publish(packet, _clock()); }
            catch (CoopOutputBackpressureException) { return false; }
            catch (CoopOutputPacketBudgetException) { return false; }
            room.SkillAdmission.Complete();
            return true;
        }
    }
}
