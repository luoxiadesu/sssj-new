using System.Net;
using System.Net.Sockets;
using System.Numerics;
using SssjServer.Core.Cooperative;
using Xunit;

namespace SssjServer.Tests;

public sealed partial class CoopTransportTests
{
    private static readonly Vector3 ActorVector = new(1, -2, .5f);
    public static IEnumerable<object[]> ActorGoldenFields()
    {
        // Literal bytes independently derived from the native Write/Reader pairs.
        yield return new object[] { 0, 1, "0000803F000000C00000003F", new CoopVectorValue(ActorVector) };
        yield return new object[] { 0, 3, "0000803F000000C00000003F", new CoopVectorValue(ActorVector) };
        yield return new object[] { 0, 4, "0000000000000000000000000000803F", new CoopRotationValue(Quaternion.Identity) };
        yield return new object[] { 0, 5, "85FFFFFF", new CoopIntValue(-123) };
        yield return new object[] { 1, 1, "0000803F000000C00000003F", new CoopVectorValue(ActorVector) };
        yield return new object[] { 1, 2, "0000803F000000C00000003F01", new CoopAimValue(ActorVector, true) };
        yield return new object[] { 1, 3, "00", new CoopBoolValue(false) };
        yield return new object[] { 1, 4, "FFFFFFFF", new CoopUIntValue(uint.MaxValue) };
        yield return new object[] { 1, 5, "01", new CoopBoolValue(true) };
        yield return new object[] { 1, 6, "02000000FFFFFFFF06E5B08FE7B1B3", new CoopBaseInfoValue(2, -1, "小米") };
        yield return new object[] { 1, 8, "FF", new CoopByteValue(255) };
        yield return new object[] { 1, 10, "FFFFFFFF01", new CoopSkipCgValue(-1, 1) };
        yield return new object[] { 1, 11, "0000803F000000C00000003F", new CoopVectorValue(ActorVector) };
        yield return new object[] { 1, 12, "0080", new CoopShortValue(short.MinValue) };
        yield return new object[] { 2, 1, "0000003FFFFFFF7F", new CoopShieldValue(.5f, int.MaxValue) };
        yield return new object[] { 2, 2, "03", new CoopByteValue(3) };
        yield return new object[] { 2, 3, "04030201", new CoopUIntValue(0x01020304) };
    }

    [Theory]
    [MemberData(nameof(ActorGoldenFields))]
    public void ActorFieldsMatchNativeLiteralBytes(int group, int id, string bytes, CoopActorValue value)
    {
        var field = new CoopActorField((byte)id, 9, value);
        var encoded = CoopActorFieldCodec.EncodeField((CoopActorGroup)group, field);
        Assert.Equal(Hex(bytes), encoded.Data.ToArray());
        Assert.Equal(field, CoopActorFieldCodec.DecodeField((CoopActorGroup)group, new((byte)id, 9, Hex(bytes))));
        Assert.Equal(9u, encoded.Version);
        // Every fixed field rejects both short and overlong bodies. BaseInfo also requires full consumption.
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeField((CoopActorGroup)group,
            encoded with { Data = encoded.Data[..^1] }));
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeField((CoopActorGroup)group,
            encoded with { Data = encoded.Data.ToArray().Concat(new byte[1]).ToArray() }));
    }

    [Fact]
    public void ActorStatusPacketMatchesLiteralNestedEnvelope()
    {
        var packet = CoopActorFieldCodec.Encode(new(CoopActorGroup.Damage, 0x1234, new[]
        {
            new CoopActorField(3, 1, new CoopVectorValue(ActorVector)),
            new CoopActorField(5, 1, new CoopIntValue(100))
        }));
        Assert.Equal(Hex("240000341202130003010000000000803F000000C00000003F0B00050100000064000000"), packet.Encode());
        var decoded = CoopActorFieldCodec.Decode(packet);
        Assert.Equal(CoopActorGroup.Damage, decoded.Group); Assert.Equal(0x1234, decoded.Entity);
        Assert.Equal(new CoopIntValue(100), decoded.Fields[1].Value);
    }

    [Theory]
    [InlineData(0, 2)] // Damage attack direction is not recovered by this codec yet.
    [InlineData(1, 13)] // Unregistered local field; CastSkill field 7 is now recovered.
    [InlineData(1, 9)]
    [InlineData(2, 4)]
    [InlineData(3, 1)]
    [InlineData(4, 1)]
    public void UnknownActorFieldsAreNeverGuessed(int group, int id)
    {
        Assert.Throws<NotSupportedException>(() => CoopActorFieldCodec.DecodeField((CoopActorGroup)group, new((byte)id, 1, new byte[16])));
        Assert.Throws<NotSupportedException>(() => CoopActorFieldCodec.EncodeField((CoopActorGroup)group, new((byte)id, 1, new CoopIntValue(1))));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void EmptyPacketsDoNotBypassUnsupportedGroupCheck(byte group)
    {
        Assert.Throws<NotSupportedException>(() => CoopActorFieldCodec.Decode(new(group, 0, Array.Empty<CoopStatusField>())));
        Assert.Throws<NotSupportedException>(() => CoopActorFieldCodec.Encode(new((CoopActorGroup)group, 0, Array.Empty<CoopActorField>())));
    }

    [Theory]
    [InlineData("0000807F0000000000000000")] // Positive infinity.
    [InlineData("00000000000080FF00000000")] // Negative infinity.
    [InlineData("00000000000000000000C07F")] // NaN.
    public void NonfiniteActorVectorsAreRejected(string bytes)
    {
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeField(CoopActorGroup.Local, new(1, 1, Hex(bytes))));
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.EncodeField(CoopActorGroup.Local, new(1, 1, new CoopVectorValue(new(float.NaN, 0, 0)))));
    }

    [Theory]
    [InlineData("02")]
    [InlineData("FF")]
    public void ActorBooleansRequireNativeCanonicalEncoding(string bytes)
        => Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeField(CoopActorGroup.Local, new(3, 1, Hex(bytes))));

    [Fact]
    public void ActorValueTypesVersionsAndDuplicateFieldsAreChecked()
    {
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.EncodeField(CoopActorGroup.Damage, new(5, 1, new CoopUIntValue(100))));
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.EncodeField(CoopActorGroup.Damage, new(5, 0, new CoopIntValue(100))));
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeField(CoopActorGroup.Damage, new(5, 0, new byte[4])));
        var field = new CoopActorField(5, 1, new CoopIntValue(100));
        Assert.Throws<ArgumentException>(() => CoopActorFieldCodec.Encode(new(CoopActorGroup.Damage, 1, new[] { field, field })));
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.EncodeField(CoopActorGroup.Player, new(1, 1, new CoopShieldValue(float.PositiveInfinity, 1))));
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.EncodeField(CoopActorGroup.Damage, new(4, 1, new CoopRotationValue(new(0, 0, 0, float.NaN)))));
    }

    [Theory]
    [InlineData("000000000000000080")]
    [InlineData("00000000000000008080808008")]
    [InlineData("0000000000000000FFFFFFFF07")]
    [InlineData("000000000000000001FF")]
    [InlineData("00000000000000000000")]
    public void HardwareStringsRejectInvalidLengthUtf8AndTrailingData(string bytes)
        => Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeField(CoopActorGroup.Local, new(6, 1, Hex(bytes))));

    [Fact]
    public void HardwareStringsUseUtf8ByteLengthAndSevenBitPrefix()
    {
        var field = new CoopActorField(6, 1, new CoopBaseInfoValue(1, 2, new string('中', 43)));
        var encoded = CoopActorFieldCodec.EncodeField(CoopActorGroup.Local, field);
        Assert.Equal(Hex("8101"), encoded.Data.Slice(8, 2).ToArray()); // 43 characters, 129 UTF-8 bytes.
        Assert.Equal(field, CoopActorFieldCodec.DecodeField(CoopActorGroup.Local, encoded));
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.EncodeField(CoopActorGroup.Local,
            field with { Value = new CoopBaseInfoValue(0, 0, new string('a', 65535)) }));
    }

    [Theory]
    [InlineData(0)] // Different player entity.
    [InlineData(1)] // An authoritative state group masquerading as input.
    [InlineData(2)] // Missing room identity.
    [InlineData(3)] // Missing role identity.
    [InlineData(4)] // Out-of-range player index.
    [InlineData(5)] // Embedded SkipCG player spoofing.
    public void TypedInputsRetainAuthenticatedIdentityAndRejectSpoofing(int variant)
    {
        var input = new CoopAuthenticatedInput(7, 101, 0, new(1, 0, new[] { new CoopStatusField(1, 1, Hex("0000803F000000C00000003F")) }));
        input = variant switch
        {
            0 => input with { Status = input.Status with { Entity = 1 } },
            1 => input with { Status = input.Status with { Group = 0 } },
            2 => input with { RoomId = 0 },
            3 => input with { RoleId = 0 },
            4 => input with { Index = 3, Status = input.Status with { Entity = 3 } },
            _ => input with { Status = new(1, 0, new[] { new CoopStatusField(10, 1, Hex("0000000001")) }) }
        };
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeInput(input));
    }

    [Fact]
    public void PredictedClientPositionDoesNotPublishAuthoritativePosition()
    {
        var rooms = new CoopTransportRooms(); var tickets = LoadRoom(rooms);
        var predicted = new CoopStatusPacket(1, tickets[0].Index, new[] { new CoopStatusField(11, 1, Hex("0000803F000000C00000003F")) });
        Assert.True(rooms.Handle(Frame(tickets[0], Cmd(28, predicted.Encode())), "peer0", out _));
        var decoded = CoopActorFieldCodec.DecodeInput(Assert.Single(rooms.TakeInputs(7)));
        Assert.Equal((7ul, tickets[0].RoleId, tickets[0].Index), (decoded.RoomId, decoded.RoleId, decoded.Index));
        Assert.Equal(new CoopVectorValue(ActorVector), Assert.Single(decoded.Status.Fields).Value);
        Assert.Empty(rooms.PendingState(7)); // Decoding is not movement approval or a simulation.
        Assert.False(rooms.Handle(Frame(tickets[0], Cmd(28, (predicted with { Group = 0 }).Encode())), "peer0", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TypedMovementInputAndTrustedHpStateUseExistingTransport(bool udp)
    {
        var rooms = new CoopTransportRooms(); var ticket = Reserve(rooms, 7, 101)[0];
        await using var host = new CoopTransportServer(rooms);
        await using var tcp = new TcpTestPeer();
        using var datagram = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        if (udp) datagram.Connect(IPAddress.Loopback, host.Port);
        else await tcp.Client.ConnectAsync(IPAddress.Loopback, host.Port);
        async Task Send(CoopFrame frame)
        {
            if (udp) await datagram.SendAsync(CoopFrameCodec.Encode(frame, CoopFrameDirection.ClientToServer));
            else await tcp.Send(frame);
        }
        async Task<CoopFrame> Read()
        {
            if (!udp) return await tcp.Read();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            return CoopFrameCodec.DecodeDatagram((await datagram.ReceiveAsync(timeout.Token)).Buffer, CoopFrameDirection.ServerToClient);
        }
        await Send(Ready(ticket)); await Eventually(() => rooms.Snapshot(7)!.Phase == CoopLoadingPhase.ClientsReady);
        await host.PermitLoadingAsync(7); await Read();
        await Send(Loaded(ticket)); await Read();
        var move = new CoopStatusPacket(1, ticket.Index, new[] { new CoopStatusField(1, 4, Hex("0000803F000000C00000003F")) });
        await Send(Frame(ticket, Cmd(28, move.Encode()))); await Eventually(() => rooms.Snapshot(7)!.PendingInputs == 1);
        var input = CoopActorFieldCodec.DecodeInput(Assert.Single(rooms.TakeInputs(7)));
        Assert.Equal(101ul, input.RoleId); Assert.Equal(4u, Assert.Single(input.Status.Fields).Version);
        var state = CoopActorFieldCodec.Encode(new(CoopActorGroup.Damage, 77, new[] { new CoopActorField(5, 1, new CoopIntValue(123)) }));
        rooms.PublishState(7, state); await host.SendPendingStateAsync(7);
        var delivered = CoopActorFieldCodec.Decode(CoopStatusPacket.Decode(Assert.Single((await Read()).Commands).Body.Span));
        Assert.Equal((ushort)77, delivered.Entity); Assert.Equal(new CoopIntValue(123), Assert.Single(delivered.Fields).Value);
        await Send(Frame(ticket, Ack(state.StatusId, 1), Cmd(10))); await Read();
        Assert.Empty(rooms.PendingState(7));
    }
}
