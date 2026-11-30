using System.Net;
using System.Net.Sockets;
using SssjServer.Core.Cooperative;
using Xunit;

namespace SssjServer.Tests;

public sealed partial class CoopTransportTests
{
    private static CoopStatusPacket Results(uint version, params int[] skills) => CoopActorFieldCodec.Encode(
        new(CoopActorGroup.Player, 0, new[] { new CoopActorField(6, version, new CoopSkillResultsValue(
            skills.Select(id => new CoopSkillResult(new(1, 0), id, 1, 2, new(0, 0), 0, true, false)))) }));
    private static CoopStatusPacket Cooldowns(uint version, params CoopSkillCooldown[] cooldowns) => CoopActorFieldCodec.Encode(
        new(CoopActorGroup.Player, 0, new[] { new CoopActorField(11, version, new CoopSkillCooldownsValue(cooldowns)) }));
    private static int[] ResultIds(CoopStatusPacket packet) => ((CoopSkillResultsValue)
        CoopActorFieldCodec.DecodeField(CoopActorGroup.Player, packet.Fields.Single(f => f.Id == 6)).Value)
        .Results.Select(r => r.SkillId).ToArray();
    private static CoopSkillCooldown[] CooldownEntries(CoopStatusPacket packet) => ((CoopSkillCooldownsValue)
        CoopActorFieldCodec.DecodeField(CoopActorGroup.Player, packet.Fields.Single(f => f.Id == 11)).Value).Cooldowns.ToArray();
    private static void Confirm(CoopTransportRooms rooms, CoopTransportTicket ticket, uint version)
        => Assert.True(rooms.Handle(Frame(ticket, Ack(Results(1).StatusId, version)), "peer" + ticket.Index, out _));

    [Fact]
    public void SkillResultsRetainUnconfirmedBatchesPerRecipientWithoutReplayingConfirmedEvents()
    {
        var rooms = new CoopTransportRooms(); var tickets = LoadRoom(rooms);
        rooms.PublishState(7, Results(1, 10, 10)); rooms.PendingState(7); Confirm(rooms, tickets[0], 1);
        rooms.PublishState(7, Results(2, 20));
        var pending = rooms.PendingState(7);
        Assert.Equal(new[] { 20 }, ResultIds(Delivered(pending.Single(d => d.Destination == "peer0"))));
        Assert.Equal(new[] { 10, 10, 20 }, ResultIds(Delivered(pending.Single(d => d.Destination == "peer1"))));
        Confirm(rooms, tickets[1], 1); // Late acknowledgement for an earlier in-flight packet.
        Assert.All(rooms.PendingState(7), d => Assert.Equal(new[] { 20 }, ResultIds(Delivered(d))));
        Confirm(rooms, tickets[0], 2); Confirm(rooms, tickets[1], 2);
        rooms.PublishState(7, Results(3, 30));
        Assert.All(rooms.PendingState(7), d => Assert.Equal(new[] { 30 }, ResultIds(Delivered(d))));
    }

    [Fact]
    public void SkillLossResendsIdenticalBytesAndEmptyDeltaDoesNotEraseEvents()
    {
        var rooms = new CoopTransportRooms(); LoadRoom(rooms); rooms.PublishState(7, Results(1, 10));
        var first = rooms.PendingState(7); var retry = rooms.PendingState(7);
        Assert.Equal(first[0].Frame, retry[0].Frame);
        rooms.PublishState(7, Results(2));
        Assert.All(rooms.PendingState(7), d => Assert.Equal(new[] { 10 }, ResultIds(Delivered(d))));
    }

    [Fact]
    public void OrdinaryUpdatesCannotRelabelConfirmedSkillResults()
    {
        var rooms = new CoopTransportRooms(); var tickets = LoadRoom(rooms);
        rooms.PublishState(7, Results(1, 10)); rooms.PendingState(7); Confirm(rooms, tickets[0], 1);
        rooms.PublishState(7, State(2, field: 2)); var pending = rooms.PendingState(7);
        Assert.DoesNotContain(Delivered(pending.Single(d => d.Destination == "peer0")).Fields, f => f.Id == 6);
        var slow = Delivered(pending.Single(d => d.Destination == "peer1"));
        Assert.Equal(1u, slow.Fields.Single(f => f.Id == 6).Version); Assert.Equal(new[] { 10 }, ResultIds(slow));
    }

    [Fact]
    public void CooldownDeltasMergeBySkillKeyAndKeepRecipientProgress()
    {
        var rooms = new CoopTransportRooms(); var tickets = LoadRoom(rooms);
        var a = new CoopSkillCooldown(10, 5, 1, 0, 100); var b = new CoopSkillCooldown(20, 8, 2, 1, -1);
        rooms.PublishState(7, Cooldowns(1, a, b)); rooms.PendingState(7); Confirm(rooms, tickets[0], 1);
        var latest = a with { SkillCd = 0, CurrentUseCount = 0, SyncVersion = int.MinValue };
        rooms.PublishState(7, Cooldowns(2, latest)); var pending = rooms.PendingState(7);
        Assert.Equal(new[] { latest }, CooldownEntries(Delivered(pending.Single(d => d.Destination == "peer0"))));
        Assert.Equal(new[] { latest, b }, CooldownEntries(Delivered(pending.Single(d => d.Destination == "peer1"))));
        rooms.PublishState(7, Cooldowns(3));
        Assert.Equal(new[] { latest, b }, CooldownEntries(Delivered(rooms.PendingState(7).Single(d => d.Destination == "peer1"))));
    }

    [Fact]
    public void FullResultBacklogRejectsWholeUpdateAndRecoversOnlyAfterSlowestPeerConfirms()
    {
        var rooms = new CoopTransportRooms(); var tickets = LoadRoom(rooms);
        rooms.PublishState(7, Results(1, Enumerable.Range(0, 254).ToArray())); rooms.PendingState(7);
        Confirm(rooms, tickets[0], 1);
        var update = Results(2, 999) with { Fields = Results(2, 999).Fields.Concat(State(2, 3).Fields).ToArray() };
        Assert.Throws<CoopOutputBackpressureException>(() => rooms.PublishState(7, update));
        var slow = Delivered(Assert.Single(rooms.PendingState(7)));
        Assert.Equal(254, ResultIds(slow).Length); Assert.DoesNotContain(slow.Fields, f => f.Id == 3);
        Confirm(rooms, tickets[1], 1); rooms.PublishState(7, update);
        Assert.All(rooms.PendingState(7), d => Assert.Equal(new[] { 999 }, ResultIds(Delivered(d))));
    }

    [Fact]
    public void CooldownCapacityFailureIsAtomicAndExistingKeysCanStillUpdate()
    {
        var rooms = new CoopTransportRooms(); LoadRoom(rooms);
        rooms.PublishState(7, Cooldowns(1, Enumerable.Range(0, 254).Select(i => new CoopSkillCooldown(i, 1, 1, 0, 0)).ToArray()));
        Assert.Throws<CoopOutputBackpressureException>(() => rooms.PublishState(7, Cooldowns(2, new CoopSkillCooldown(999, 0, 0, 0, 0))));
        rooms.PublishState(7, Cooldowns(2, new CoopSkillCooldown(0, 9, 2, 1, 3)));
        Assert.All(rooms.PendingState(7), d =>
        { var entries = CooldownEntries(Delivered(d)); Assert.Equal(254, entries.Length); Assert.Equal(9f, entries[0].SkillCd); });
    }

    [Theory]
    [InlineData(6)]
    [InlineData(11)]
    public void MalformedSkillOutputCannotCommitOrdinaryFields(byte field)
    {
        var rooms = new CoopTransportRooms(); LoadRoom(rooms); rooms.PublishState(7, State());
        Assert.Throws<InvalidDataException>(() => rooms.PublishState(7, new(2, 0,
            new[] { State(2, 3).Fields[0], new CoopStatusField(field, 2, new byte[] { 1 }) })));
        Assert.All(rooms.PendingState(7), d => Assert.Equal(new byte[] { 2 }, Delivered(d).Fields.Select(f => f.Id)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnconfirmedResultExpiryInterruptsRatherThanSilentlyDroppingHistory(bool publish)
    {
        var now = DateTimeOffset.UtcNow; var rooms = new CoopTransportRooms(() => now); var tickets = LoadRoom(rooms);
        rooms.PublishState(7, Results(1, 10)); rooms.PendingState(7); Confirm(rooms, tickets[0], 1);
        Assert.True(rooms.Handle(Frame(tickets[0], Input(2, 1)), "peer0", out _));
        now += TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1);
        Assert.Single(rooms.PendingState(7)); now += TimeSpan.FromTicks(1);
        if (publish) Assert.Throws<InvalidOperationException>(() => rooms.PublishState(7, State(2)));
        Assert.Empty(rooms.PendingState(7)); Assert.Equal(CoopLoadingPhase.Interrupted, rooms.Snapshot(7)!.Phase);
        Assert.Empty(rooms.TakeInputs(7)); Assert.False(rooms.Handle(Frame(tickets[1], Cmd(10)), "peer1", out _));
    }

    [Fact]
    public void ConfirmedResultsAndCooldownStateDoNotExpireOrLeakIntoNewReservations()
    {
        var now = DateTimeOffset.UtcNow; var rooms = new CoopTransportRooms(() => now); var tickets = LoadRoom(rooms);
        rooms.PublishState(7, Results(1, 10)); rooms.PendingState(7);
        foreach (var t in tickets) Confirm(rooms, t, 1);
        rooms.PublishState(7, Cooldowns(2, new CoopSkillCooldown(10, 5, 1, 0, 0)));
        now += TimeSpan.FromSeconds(31);
        Assert.Equal(CoopLoadingPhase.Loaded, rooms.Snapshot(7)!.Phase);
        Assert.All(rooms.PendingState(7), d => Assert.Single(CooldownEntries(Delivered(d))));
        rooms.Revoke(7); LoadRoom(rooms); rooms.PublishState(7, Results(1, 99));
        Assert.All(rooms.PendingState(7), d => Assert.Equal(new[] { 99 }, ResultIds(Delivered(d))));
    }

    [Fact]
    public void InvalidAcknowledgementFrameCannotPruneSkillHistory()
    {
        var rooms = new CoopTransportRooms(); var tickets = LoadRoom(rooms);
        rooms.PublishState(7, Results(1, 10)); rooms.PendingState(7);
        Assert.False(rooms.Handle(Frame(tickets[0], Ack(Results(1).StatusId, 1), Cmd(255)), "peer0", out _));
        rooms.PublishState(7, Results(2, 20));
        Assert.All(rooms.PendingState(7), d => Assert.Equal(new[] { 10, 20 }, ResultIds(Delivered(d))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SkillRetentionResendAndLateAcknowledgementUseRealSockets(bool udp)
    {
        var rooms = new CoopTransportRooms(); var ticket = Reserve(rooms, 7, 101)[0];
        await using var host = new CoopTransportServer(rooms); await using var tcp = new TcpTestPeer();
        using var datagram = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        if (udp) datagram.Connect(IPAddress.Loopback, host.Port); else await tcp.Client.ConnectAsync(IPAddress.Loopback, host.Port);
        async Task Send(CoopFrame frame)
        { if (udp) await datagram.SendAsync(CoopFrameCodec.Encode(frame, CoopFrameDirection.ClientToServer)); else await tcp.Send(frame); }
        async Task<CoopFrame> Read()
        {
            if (!udp) return await tcp.Read(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            return CoopFrameCodec.DecodeDatagram((await datagram.ReceiveAsync(timeout.Token)).Buffer, CoopFrameDirection.ServerToClient);
        }
        async Task<CoopStatusPacket> ReceiveState()
        { await host.SendPendingStateAsync(7); return CoopStatusPacket.Decode(Assert.Single((await Read()).Commands).Body.Span); }
        await Send(Ready(ticket)); await Eventually(() => rooms.Snapshot(7)!.Phase == CoopLoadingPhase.ClientsReady);
        await host.PermitLoadingAsync(7); await Read(); await Send(Loaded(ticket)); await Read();
        rooms.PublishState(7, Results(1, 10)); Assert.Equal(new[] { 10 }, ResultIds(await ReceiveState()));
        rooms.PublishState(7, Results(2, 20)); Assert.Equal(new[] { 10, 20 }, ResultIds(await ReceiveState()));
        await Send(Frame(ticket, Ack(Results(1).StatusId, 1), Cmd(10))); await Read();
        Assert.Equal(new[] { 20 }, ResultIds(await ReceiveState()));
        await Send(Frame(ticket, Ack(Results(1).StatusId, 2), Cmd(10))); await Read();
        rooms.PublishState(7, Results(3, 30)); Assert.Equal(new[] { 30 }, ResultIds(await ReceiveState()));
    }
}
