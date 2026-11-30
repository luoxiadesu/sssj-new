using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using SssjServer.Core.Cooperative;
using Xunit;

namespace SssjServer.Tests;

public sealed partial class CoopTransportTests
{
    private static CoopStatusPacket State(uint version = 1, byte field = 2, byte group = 2, ushort entity = 0)
        => new(group, entity, new[] { new CoopStatusField(field, version, Hex("1234")) });
    private static CoopCommand Ack(int id, uint version)
    {
        var bytes = new byte[9]; bytes[0] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), id);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(5), version);
        return Cmd(14, bytes);
    }
    private static CoopStatusPacket Delivered(CoopDelivery delivery)
        => CoopStatusPacket.Decode(Assert.Single(CoopFrameCodec.DecodeDatagram(delivery.Frame,
            CoopFrameDirection.ServerToClient).Commands).Body.Span);

    [Fact]
    public void StateEncodingMatchesIndependentNativeLayoutAndStatusId()
    {
        Assert.Equal(Hex("0F0002020001090002010000001234"), State(entity: 2).Encode());
        Assert.Equal(0x08000002, State(entity: 2).StatusId);
        Assert.Equal(0x1000ffff, State(group: 4, entity: ushort.MaxValue).StatusId);
        Assert.Equal(State().Encode(), CoopStatusPacket.Decode(State().Encode()).Encode());
    }

    [Theory]
    [InlineData(5, 1, 0)]
    [InlineData(1, 1, 0)] // LocalStatus belongs to client input, not authoritative output.
    [InlineData(2, 0, 0)]
    [InlineData(2, 1, 60000)]
    public void InvalidBackendOutputLeavesSnapshotUntouched(byte group, uint version, int bytes)
    {
        var rooms = new CoopTransportRooms(); LoadRoom(rooms);
        rooms.PublishState(7, State());
        Assert.ThrowsAny<ArgumentException>(() => rooms.PublishState(7, new(group, 1,
            new[] { new CoopStatusField(2, version, new byte[bytes]) })));
        Assert.Equal(2, rooms.PendingState(7).Count);
        Assert.All(rooms.PendingState(7), d => Assert.Equal(0, Delivered(d).Entity));
    }

    [Fact]
    public void OutputRequiresLoadedRoomAndCannotSurviveRevocation()
    {
        var rooms = new CoopTransportRooms(); var t = Reserve(rooms);
        Assert.Throws<InvalidOperationException>(() => rooms.PublishState(7, State()));
        Assert.Empty(rooms.PendingState(7));
        for (int i = 0; i < t.Count; i++) rooms.Handle(Ready(t[i]), "peer" + i, out _);
        rooms.PermitLoading(7); rooms.Handle(Loaded(t[0]), "peer0", out _);
        Assert.Throws<InvalidOperationException>(() => rooms.PublishState(7, State()));
        rooms.Handle(Loaded(t[1]), "peer1", out _); rooms.PublishState(7, State());
        rooms.Revoke(7); LoadRoom(rooms);
        Assert.Empty(rooms.PendingState(7));
        Assert.False(rooms.Handle(Frame(t[0], Ack(State().StatusId, 1)), "peer0", out _));
    }

    [Fact]
    public void AcknowledgementsArePerPeerAndLostPacketsAreResent()
    {
        var rooms = new CoopTransportRooms(); var t = LoadRoom(rooms); rooms.PublishState(7, State());
        Assert.Equal(2, rooms.PendingState(7).Count); Assert.Equal(2, rooms.PendingState(7).Count);
        Assert.True(rooms.Handle(Frame(t[0], Ack(State().StatusId, 1)), "peer0", out _));
        Assert.Equal("peer1", Assert.Single(rooms.PendingState(7)).Destination);
        Assert.True(rooms.Handle(Frame(t[1], Ack(State().StatusId, 1)), "peer1", out _));
        Assert.Empty(rooms.PendingState(7));
    }

    [Fact]
    public void DeltaPreservesMissedFieldsAndOldAcknowledgementsCannotRollBack()
    {
        var rooms = new CoopTransportRooms(); var t = LoadRoom(rooms); rooms.PublishState(7, State()); rooms.PendingState(7);
        rooms.Handle(Frame(t[0], Ack(State().StatusId, 1)), "peer0", out _);
        rooms.PublishState(7, State(2, field: 3));
        var pending = rooms.PendingState(7);
        Assert.Equal(3, Assert.Single(Delivered(pending.Single(d => d.Destination == "peer0")).Fields).Id);
        Assert.Equal(new byte[] { 2, 3 }, Delivered(pending.Single(d => d.Destination == "peer1")).Fields.Select(f => f.Id));
        rooms.Handle(Frame(t[0], Ack(State().StatusId, 2)), "peer0", out _);
        rooms.Handle(Frame(t[0], Ack(State().StatusId, 1)), "peer0", out _);
        Assert.Equal("peer1", Assert.Single(rooms.PendingState(7)).Destination);
    }

    [Fact]
    public void CallerBufferMutationCannotChangePublishedStateOrOtherRecipients()
    {
        var rooms = new CoopTransportRooms(); LoadRoom(rooms);
        var data = Hex("1234"); var fields = new[] { new CoopStatusField(2, 1, data) };
        rooms.PublishState(7, new(2, 0, fields)); data[0] = 0xff; fields[0] = new(3, 99, new byte[0]);
        var pending = rooms.PendingState(7); pending[0].Frame[^1] = 0xff;
        Assert.All(rooms.PendingState(7), d => Assert.Equal(Hex("1234"), Assert.Single(Delivered(d).Fields).Data.ToArray()));
    }

    [Theory]
    [InlineData(0)] // Future version.
    [InlineData(1)] // Known entity not offered to this peer yet.
    [InlineData(2)] // Unknown entity.
    [InlineData(3)] // Valid ack followed by invalid command.
    [InlineData(4)] // Duplicate version keys.
    public void InvalidWholeFrameCannotSuppressOutput(int variant)
    {
        var rooms = new CoopTransportRooms(); var t = LoadRoom(rooms); rooms.PublishState(7, State());
        if (variant != 1) rooms.PendingState(7);
        var ack = Ack(State().StatusId, 1);
        var commands = variant switch
        {
            0 => new[] { Ack(State().StatusId, 2) },
            2 => new[] { Ack(State(entity: 1).StatusId, 1) },
            3 => new[] { ack, Cmd(255) },
            4 => new[] { Cmd(14, new byte[] { 2 }.Concat(ack.Body.ToArray().Skip(1)).Concat(ack.Body.ToArray().Skip(1)).ToArray()) },
            _ => new[] { ack }
        };
        Assert.False(rooms.Handle(Frame(t[0], commands), "peer0", out _));
        Assert.Equal(2, rooms.PendingState(7).Count);
    }

    [Fact]
    public void QueueBackpressureRollsBackValidAcknowledgementToo()
    {
        var rooms = new CoopTransportRooms(); var t = LoadRoom(rooms); rooms.PublishState(7, State()); rooms.PendingState(7);
        for (uint i = 1; i <= 128; i++) rooms.Handle(Frame(t[0], Input(2, i)), "peer0", out _);
        var frame = Frame(t[0], Ack(State().StatusId, 1), Input(2, 129));
        Assert.False(rooms.Handle(frame, "peer0", out _)); Assert.Equal(2, rooms.PendingState(7).Count);
        rooms.TakeInputs(7); Assert.True(rooms.Handle(frame, "peer0", out _));
        Assert.Equal("peer1", Assert.Single(rooms.PendingState(7)).Destination);
    }

    [Fact]
    public void VersionsMustAdvanceWholeEntityAndCannotPartiallyPublish()
    {
        var rooms = new CoopTransportRooms(); LoadRoom(rooms); rooms.PublishState(7, State(5));
        Assert.Throws<ArgumentException>(() => rooms.PublishState(7, State(5, 3)));
        Assert.Throws<ArgumentException>(() => rooms.PublishState(7, new(2, 0,
            new[] { new CoopStatusField(2, 6, new byte[1]), new CoopStatusField(3, 4, new byte[1]) })));
        Assert.All(rooms.PendingState(7), d => Assert.Equal(5u, Assert.Single(Delivered(d).Fields).Version));
        rooms.PublishState(7, State(uint.MaxValue));
        Assert.Throws<ArgumentException>(() => rooms.PublishState(7, State(1)));
    }

    [Fact]
    public void DuplicateEmptyAndOversizedMergedFieldsAreRejected()
    {
        var rooms = new CoopTransportRooms(); LoadRoom(rooms);
        Assert.Throws<ArgumentException>(() => rooms.PublishState(7, new(2, 0, Array.Empty<CoopStatusField>())));
        Assert.Throws<ArgumentException>(() => rooms.PublishState(7, new(2, 0, new[] { State().Fields[0], State().Fields[0] })));
        rooms.PublishState(7, new(2, 0, new[] { new CoopStatusField(2, 1, new byte[40000]) }));
        Assert.ThrowsAny<ArgumentException>(() => rooms.PublishState(7, new(2, 0, new[] { new CoopStatusField(3, 2, new byte[30000]) })));
        Assert.All(rooms.PendingState(7), d => Assert.Single(Delivered(d).Fields));
    }

    [Fact]
    public void EntityAndByteBudgetsRejectOnlyTheExcessUpdate()
    {
        var rooms = new CoopTransportRooms(); LoadRoom(rooms);
        for (ushort i = 0; i < 256; i++) rooms.PublishState(7, State(entity: i));
        Assert.Throws<CoopOutputBackpressureException>(() => rooms.PublishState(7, State(entity: 256)));
        Assert.Equal(512, rooms.PendingState(7).Count);
        rooms.Revoke(7); LoadRoom(rooms);
        for (ushort i = 0; i < 17; i++) rooms.PublishState(7, new(2, i, new[] { new CoopStatusField(2, 1, new byte[59980]) }));
        Assert.Throws<CoopOutputBackpressureException>(() => rooms.PublishState(7, new(2, 17, new[] { new CoopStatusField(2, 1, new byte[59980]) })));
        Assert.Equal(34, rooms.PendingState(7).Count);
    }

    [Fact]
    public void InterruptedExpiredAndOtherRoomsNeverReceiveState()
    {
        var now = DateTimeOffset.UtcNow; var rooms = new CoopTransportRooms(() => now); LoadRoom(rooms);
        Reserve(rooms, 8, 303); rooms.PublishState(7, State());
        Assert.Empty(rooms.PendingState(8)); rooms.Detach("peer0"); Assert.Empty(rooms.PendingState(7));
        Assert.Throws<InvalidOperationException>(() => rooms.PublishState(7, State(2)));
        now = now.AddMinutes(5); Assert.Empty(rooms.PendingState(7)); Assert.Null(rooms.Snapshot(7));
    }

    [Fact]
    public void FieldCountBoundRejectsMergedOverflowWithoutDroppingExistingFields()
    {
        var rooms = new CoopTransportRooms(); LoadRoom(rooms);
        var fields = Enumerable.Range(0, 255).Select(i => new CoopStatusField((byte)i, 1, i is 6 or 11 ? new byte[] { 0 } : Array.Empty<byte>())).ToArray();
        rooms.PublishState(7, new(2, 0, fields));
        Assert.Throws<ArgumentException>(() => rooms.PublishState(7, State(2, field: 255)));
        Assert.All(rooms.PendingState(7), d => Assert.Equal(255, Delivered(d).Fields.Count));
        rooms.PublishState(7, State(2, field: 0));
        Assert.All(rooms.PendingState(7), d => Assert.Equal(255, Delivered(d).Fields.Count));
    }

    [Fact]
    public async Task ConcurrentBackendUpdatesNeverRegressTheWatermark()
    {
        var rooms = new CoopTransportRooms(); LoadRoom(rooms);
        await Task.WhenAll(Enumerable.Range(1, 64).Select(i => Task.Run(() =>
        {
            try { rooms.PublishState(7, State((uint)i)); }
            catch (ArgumentException) { /* A newer update won the room lock. */ }
        })));
        Assert.All(rooms.PendingState(7), d => Assert.Equal(64u, Assert.Single(Delivered(d).Fields).Version));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeStateAndAcknowledgementTravelThroughRealSockets(bool udp)
    {
        var rooms = new CoopTransportRooms(); var t = Reserve(rooms, 7, 101)[0];
        await using var host = new CoopTransportServer(rooms);
        await using var tcp = new TcpTestPeer();
        using var datagram = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        if (udp) datagram.Connect(IPAddress.Loopback, host.Port);
        else await tcp.Client.ConnectAsync(IPAddress.Loopback, host.Port);
        async Task Send(CoopFrame f)
        {
            if (udp) await datagram.SendAsync(CoopFrameCodec.Encode(f, CoopFrameDirection.ClientToServer));
            else await tcp.Send(f);
        }
        async Task<CoopFrame> Read()
        {
            if (!udp) return await tcp.Read();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            return CoopFrameCodec.DecodeDatagram((await datagram.ReceiveAsync(timeout.Token)).Buffer, CoopFrameDirection.ServerToClient);
        }
        await Send(Ready(t)); await Eventually(() => rooms.Snapshot(7)!.Phase == CoopLoadingPhase.ClientsReady);
        await host.PermitLoadingAsync(7); Assert.Equal(2, Assert.Single((await Read()).Commands).Type);
        await Send(Loaded(t)); Assert.Equal(4, Assert.Single((await Read()).Commands).Type);
        rooms.PublishState(7, State()); await host.SendPendingStateAsync(7);
        Assert.Equal(State().Encode(), Assert.Single((await Read()).Commands).Body.ToArray());
        await Send(Frame(t, Ack(State().StatusId, 1), Cmd(10)));
        Assert.Equal(10, Assert.Single((await Read()).Commands).Type);
        Assert.Empty(rooms.PendingState(7));
    }
}
