using SssjServer.Core.Cooperative;
using Xunit;

namespace SssjServer.Tests;

public sealed partial class CoopTransportTests
{
    private static CoopSkillActor[] SkillActors() => new[]
    {
        new CoopSkillActor(101, 0, 42, 0, 0, new[] { new CoopAllowedSkill(100, 2), new CoopAllowedSkill(101, 3), new CoopAllowedSkill(20068, 1) }),
        new CoopSkillActor(202, 1, 99, 0, 0, new[] { new CoopAllowedSkill(100, 2) })
    };
    private static CoopTransportTicket[] LoadSkillRoom(CoopTransportRooms rooms, CoopSkillActor[]? actors = null)
    {
        var tickets = Reserve(rooms).ToArray(); rooms.ConfigureSkillAdmission(7, actors ?? SkillActors());
        for (int i = 0; i < tickets.Length; i++) rooms.Handle(Ready(tickets[i]), "peer" + i, out _);
        rooms.PermitLoading(7);
        for (int i = 0; i < tickets.Length; i++) rooms.Handle(Loaded(tickets[i]), "peer" + i, out _);
        return tickets;
    }
    private static CoopSkillCommand CastRequest(int sync = 1, int skill = 100, int level = 2, int girl = 42)
        => new(new(1, 0), skill, level, 3, new(0, 0), girl, sync);
    private static CoopCommand CastInput(uint outer, params CoopSkillCommand[] commands) => Cmd(28, CoopActorFieldCodec.Encode(
        new(CoopActorGroup.Local, 0, new[] { new CoopActorField(7, outer, new CoopSkillCommandsValue(commands)) })).Encode());
    private static CoopSkillOutcome OutcomeFor(CoopSkillRequest request, bool success = false)
    {
        var c = request.Command;
        return new(new(c.Direction, c.SkillId, c.Level, c.Range, c.MoveDirection, c.GirlIndex, success, false),
            new(c.SkillId, 0, 0, c.GirlIndex, c.SyncVersion));
    }

    [Fact]
    public void AdmissionSeparatesSkillInputsAndDoesNotAutomaticallyExecuteOrPublish()
    {
        var rooms = new CoopTransportRooms(); var t = LoadSkillRoom(rooms);
        Assert.True(rooms.Handle(Frame(t[0], CastInput(1, CastRequest()), Input(2, 1)), "peer0", out _));
        var r = Assert.IsType<CoopSkillRequest>(rooms.PeekSkillRequest(7)); Assert.Equal(101ul, r.RoleId);
        Assert.Equal(42, r.Command.GirlIndex); Assert.Equal(r, rooms.PeekSkillRequest(7));
        Assert.Equal(new byte[] { 2 }, Assert.Single(rooms.TakeInputs(7)).Status.Fields.Select(f => f.Id));
        Assert.False(rooms.FlushSkillOutcome(7)); Assert.Empty(rooms.PendingState(7));
    }

    [Theory]
    [InlineData(999, 2, 42)]
    [InlineData(100, 3, 42)]
    [InlineData(100, 2, 99)]
    [InlineData(100, 2, -1)]
    public void ForgedSkillLevelOrActorRejectsWholeFrameWithoutAdvancingCounters(int skill, int level, int girl)
    {
        var rooms = new CoopTransportRooms(); var t = LoadSkillRoom(rooms);
        Assert.False(rooms.Handle(Frame(t[0], CastInput(1, CastRequest(), CastRequest(2, skill, level, girl)), Input(2, 1)), "peer0", out _));
        Assert.Null(rooms.PeekSkillRequest(7)); Assert.Empty(rooms.TakeInputs(7));
        Assert.True(rooms.Handle(Frame(t[0], CastInput(1, CastRequest())), "peer0", out _)); Assert.NotNull(rooms.PeekSkillRequest(7));
    }

    [Fact]
    public void SignedMainCounterIsSharedAcrossSkillsButIndependentFromMovement()
    {
        var rooms = new CoopTransportRooms(); var t = LoadSkillRoom(rooms);
        Assert.True(rooms.Handle(Frame(t[0], CastInput(1, CastRequest(), CastRequest(1), CastRequest(1, 101, 3),
            CastRequest(1, 20068, 1), CastRequest(2, 101, 3))), "peer0", out _));
        var ids = new List<int>();
        while (rooms.PeekSkillRequest(7) is { } r)
        { ids.Add(r.Command.SkillId); Assert.True(rooms.StageSkillOutcome(7, r.Id, OutcomeFor(r))); Assert.True(rooms.FlushSkillOutcome(7)); }
        Assert.Equal(new[] { 100, 20068, 101 }, ids);
        Assert.True(rooms.Handle(Frame(t[0], CastInput(2, CastRequest(2), CastRequest(-1))), "peer0", out _));
        Assert.Null(rooms.PeekSkillRequest(7));
    }

    [Fact]
    public void TrustedSignedBaselineIsNotAssumedZeroAndCannotWrap()
    {
        var rooms = new CoopTransportRooms(); var actors = SkillActors(); actors[0] = actors[0] with { MainSyncVersion = -3 };
        var t = LoadSkillRoom(rooms, actors);
        Assert.True(rooms.Handle(Frame(t[0], CastInput(1, CastRequest(-2))), "peer0", out _));
        var r = rooms.PeekSkillRequest(7)!; rooms.StageSkillOutcome(7, r.Id, OutcomeFor(r)); rooms.FlushSkillOutcome(7);
        Assert.True(rooms.Handle(Frame(t[0], CastInput(2, CastRequest(int.MaxValue))), "peer0", out _));
        r = rooms.PeekSkillRequest(7)!; rooms.StageSkillOutcome(7, r.Id, OutcomeFor(r)); rooms.FlushSkillOutcome(7);
        Assert.True(rooms.Handle(Frame(t[0], CastInput(3, CastRequest(int.MinValue))), "peer0", out _));
        Assert.Null(rooms.PeekSkillRequest(7));
    }

    [Fact]
    public void PendingAdmissionCapacityRollsBackBatchAndRecoversAfterPublication()
    {
        var rooms = new CoopTransportRooms(); var t = LoadSkillRoom(rooms);
        Assert.False(rooms.Handle(Frame(t[0], CastInput(1, Enumerable.Range(1, 129).Select(i => CastRequest(i)).ToArray())), "peer0", out _));
        Assert.Null(rooms.PeekSkillRequest(7));
        Assert.True(rooms.Handle(Frame(t[0], CastInput(1, Enumerable.Range(1, 128).Select(i => CastRequest(i)).ToArray())), "peer0", out _));
        Assert.False(rooms.Handle(Frame(t[0], CastInput(2, CastRequest(129))), "peer0", out _));
        var r = rooms.PeekSkillRequest(7)!; rooms.StageSkillOutcome(7, r.Id, OutcomeFor(r)); rooms.FlushSkillOutcome(7);
        Assert.True(rooms.Handle(Frame(t[0], CastInput(2, CastRequest(129))), "peer0", out _));
    }

    [Fact]
    public void StagedOutcomeSurvivesOutputBackpressureAndIsPublishedOnceAfterConfirmation()
    {
        var rooms = new CoopTransportRooms(); var t = LoadSkillRoom(rooms);
        rooms.PublishState(7, Results(10, Enumerable.Range(0, 254).ToArray())); rooms.PendingState(7);
        Assert.True(rooms.Handle(Frame(t[0], CastInput(1, CastRequest())), "peer0", out _));
        var r = rooms.PeekSkillRequest(7)!; var outcome = OutcomeFor(r);
        Assert.True(rooms.StageSkillOutcome(7, r.Id, outcome)); Assert.False(rooms.FlushSkillOutcome(7));
        Assert.False(rooms.FlushSkillOutcome(7)); Assert.Equal(r, rooms.PeekSkillRequest(7));
        Assert.Throws<InvalidOperationException>(() => rooms.StageSkillOutcome(7, r.Id, OutcomeFor(r, true)));
        Confirm(rooms, t[0], 10); Confirm(rooms, t[1], 10);
        Assert.True(rooms.FlushSkillOutcome(7)); Assert.False(rooms.FlushSkillOutcome(7)); Assert.Null(rooms.PeekSkillRequest(7));
        Assert.All(rooms.PendingState(7), d =>
        {
            var packet = Delivered(d); Assert.Equal(new[] { 100 }, ResultIds(packet));
            Assert.All(packet.Fields, f => Assert.Equal(11u, f.Version));
            Assert.Equal(1, Assert.Single(CooldownEntries(packet)).SyncVersion);
        });
        Assert.True(rooms.Handle(Frame(t[0], CastInput(2, CastRequest())), "peer0", out _)); Assert.Null(rooms.PeekSkillRequest(7));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void MismatchedOrNonfiniteOutcomeCannotConsumeRequest(int variant)
    {
        var rooms = new CoopTransportRooms(); var t = LoadSkillRoom(rooms);
        rooms.Handle(Frame(t[0], CastInput(1, CastRequest())), "peer0", out _); var r = rooms.PeekSkillRequest(7)!;
        var outcome = OutcomeFor(r);
        if (variant == 0) outcome = outcome with { Result = outcome.Result with { GirlIndex = 99 } };
        if (variant == 1) outcome = outcome with { Cooldown = outcome.Cooldown! with { SyncVersion = 99 } };
        if (variant == 2) outcome = outcome with { Result = outcome.Result with { Range = float.NaN } };
        if (variant == 2) Assert.Throws<InvalidDataException>(() => rooms.StageSkillOutcome(7, r.Id, outcome));
        else Assert.Throws<ArgumentException>(() => rooms.StageSkillOutcome(7, r.Id, outcome));
        Assert.False(rooms.FlushSkillOutcome(7)); Assert.Equal(r, rooms.PeekSkillRequest(7));
        Assert.False(rooms.StageSkillOutcome(7, Guid.NewGuid(), OutcomeFor(r))); Assert.Empty(rooms.PendingState(7));
    }

    [Fact]
    public void ConfigureIsOnceBeforeLoadingAndReservationRecreationInvalidatesOldRequestIds()
    {
        var rooms = new CoopTransportRooms(); var t = LoadSkillRoom(rooms);
        Assert.Throws<InvalidOperationException>(() => rooms.ConfigureSkillAdmission(7, SkillActors()));
        rooms.Handle(Frame(t[0], CastInput(1, CastRequest())), "peer0", out _); var old = rooms.PeekSkillRequest(7)!;
        rooms.Revoke(7); t = LoadSkillRoom(rooms); rooms.Handle(Frame(t[0], CastInput(1, CastRequest())), "peer0", out _);
        Assert.False(rooms.StageSkillOutcome(7, old.Id, OutcomeFor(old))); Assert.NotEqual(old.Id, rooms.PeekSkillRequest(7)!.Id);
        rooms.Detach("peer0"); Assert.Null(rooms.PeekSkillRequest(7)); Assert.False(rooms.FlushSkillOutcome(7));
    }

    [Fact]
    public void DatagramBudgetAndVersionExhaustionRetainStagedOutcome()
    {
        var rooms = new CoopTransportRooms(); var t = LoadSkillRoom(rooms);
        rooms.PublishState(7, new(2, 0, new[] { new CoopStatusField(2, 1, new byte[59980]) }));
        rooms.Handle(Frame(t[0], CastInput(1, CastRequest())), "peer0", out _); var r = rooms.PeekSkillRequest(7)!;
        rooms.StageSkillOutcome(7, r.Id, OutcomeFor(r)); Assert.False(rooms.FlushSkillOutcome(7));
        rooms.PublishState(7, State(uint.MaxValue));
        Assert.Throws<InvalidOperationException>(() => rooms.FlushSkillOutcome(7)); Assert.Equal(r, rooms.PeekSkillRequest(7));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SkillAdmissionAndStagedResultUseActualTcpAndUdp(bool udp)
    {
        var rooms = new CoopTransportRooms(); var ticket = Reserve(rooms, 7, 101)[0];
        rooms.ConfigureSkillAdmission(7, new[] { SkillActors()[0] });
        await using var host = new CoopTransportServer(rooms); await using var tcp = new TcpTestPeer();
        using var datagram = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        if (udp) datagram.Connect(System.Net.IPAddress.Loopback, host.Port);
        else await tcp.Client.ConnectAsync(System.Net.IPAddress.Loopback, host.Port);
        async Task Send(CoopFrame frame)
        { if (udp) await datagram.SendAsync(CoopFrameCodec.Encode(frame, CoopFrameDirection.ClientToServer)); else await tcp.Send(frame); }
        async Task<CoopFrame> Read()
        {
            if (!udp) return await tcp.Read(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            return CoopFrameCodec.DecodeDatagram((await datagram.ReceiveAsync(timeout.Token)).Buffer, CoopFrameDirection.ServerToClient);
        }
        await Send(Ready(ticket)); await Eventually(() => rooms.Snapshot(7)!.Phase == CoopLoadingPhase.ClientsReady);
        await host.PermitLoadingAsync(7); await Read(); await Send(Loaded(ticket)); await Read();
        await Send(Frame(ticket, CastInput(1, CastRequest()))); await Eventually(() => rooms.PeekSkillRequest(7) is not null);
        var request = rooms.PeekSkillRequest(7)!; Assert.Empty(rooms.TakeInputs(7)); Assert.Empty(rooms.PendingState(7));
        Assert.True(rooms.StageSkillOutcome(7, request.Id, OutcomeFor(request))); Assert.True(rooms.FlushSkillOutcome(7));
        await host.SendPendingStateAsync(7); var packet = CoopStatusPacket.Decode(Assert.Single((await Read()).Commands).Body.Span);
        Assert.Equal(new[] { 100 }, ResultIds(packet));
        await Send(Frame(ticket, Ack(packet.StatusId, packet.Fields.Max(f => f.Version)), CastInput(2, CastRequest()), Cmd(10))); await Read();
        Assert.Null(rooms.PeekSkillRequest(7)); Assert.Empty(rooms.PendingState(7));
    }
}
