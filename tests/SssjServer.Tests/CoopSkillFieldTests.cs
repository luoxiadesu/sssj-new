using System.Net;
using System.Net.Sockets;
using System.Numerics;
using SssjServer.Core.Cooperative;
using Xunit;

namespace SssjServer.Tests;

public sealed partial class CoopTransportTests
{
    private const string SkillCommandHex = "010000803F000000C078563412030000000000003F0000803E000040BF0200000004030201";
    private const string SkillResultHex = "010000803F000000C078563412030000000000003F0000803E000040BF020000000100";
    private const string SkillCooldownHex = "017856341200002040FFFFFFFF0200000004030201";
    private static readonly CoopSkillCommand SkillCommand = new(new(1,-2),0x12345678,3,.5f,new(.25f,-.75f),2,0x01020304);
    private static readonly CoopSkillResult SkillResult = new(new(1,-2),0x12345678,3,.5f,new(.25f,-.75f),2,true,false);
    private static readonly CoopSkillCooldown SkillCooldown = new(0x12345678,2.5f,-1,2,0x01020304);

    private static CoopActorValue SkillValue(int kind, int count = 1) => kind switch
    {
        0 => new CoopSkillCommandsValue(Enumerable.Repeat(SkillCommand, count)),
        1 => new CoopSkillResultsValue(Enumerable.Repeat(SkillResult, count)),
        _ => new CoopSkillCooldownsValue(Enumerable.Range(0,count).Select(i => SkillCooldown with { SkillId = i+0x12345678 }))
    };
    private static (CoopActorGroup Group, byte Id, int Size, string Hex) SkillSchema(int kind) => kind switch
    {
        0 => (CoopActorGroup.Local, 7, 36, SkillCommandHex),
        1 => (CoopActorGroup.Player, 6, 34, SkillResultHex),
        _ => (CoopActorGroup.Player, 11, 20, SkillCooldownHex)
    };
    private static void EqualSkills(CoopActorValue expected, CoopActorValue actual)
    {
        switch(expected,actual)
        {
            case (CoopSkillCommandsValue a, CoopSkillCommandsValue b): Assert.Equal(a.Commands.ToArray(),b.Commands.ToArray()); break;
            case (CoopSkillResultsValue a, CoopSkillResultsValue b): Assert.Equal(a.Results.ToArray(),b.Results.ToArray()); break;
            case (CoopSkillCooldownsValue a, CoopSkillCooldownsValue b): Assert.Equal(a.Cooldowns.ToArray(),b.Cooldowns.ToArray()); break;
            default: Assert.Fail("Skill payload type differs"); break;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void SkillListsMatchOriginalArm64WriterFixtures(int kind)
    {
        var schema=SkillSchema(kind); var value=SkillValue(kind);
        var encoded=CoopActorFieldCodec.EncodeField(schema.Group,new(schema.Id,1,value));
        Assert.Equal(Hex(schema.Hex),encoded.Data.ToArray());
        EqualSkills(value,CoopActorFieldCodec.DecodeField(schema.Group,new(schema.Id,1,Hex(schema.Hex))).Value);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void EmptySkillListsAreEncodedAsOneCountByte(int kind)
    {
        var schema=SkillSchema(kind);var value=SkillValue(kind,0);
        Assert.Equal(new byte[1],CoopActorFieldCodec.EncodeField(schema.Group,new(schema.Id,1,value)).Data.ToArray());
        EqualSkills(value,CoopActorFieldCodec.DecodeField(schema.Group,new(schema.Id,1,new byte[1])).Value);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void SkillListsRejectEveryTruncationAndIncorrectCount(int kind)
    {
        var schema=SkillSchema(kind);var bytes=Hex(schema.Hex);
        for(int size=0;size<bytes.Length;size++)
            Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeField(schema.Group,new(schema.Id,1,bytes[..size])));
        foreach(byte count in new byte[] {0,2,254,255})
        {
            var wrong=bytes.ToArray();wrong[0]=count;
            Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeField(schema.Group,new(schema.Id,1,wrong)));
        }
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeField(schema.Group,new(schema.Id,1,bytes.Concat(new byte[1]).ToArray())));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void SkillListsReach254WithoutNativeCountOverflow(int kind)
    {
        var schema=SkillSchema(kind);var value=SkillValue(kind,254);
        var encoded=CoopActorFieldCodec.EncodeField(schema.Group,new(schema.Id,uint.MaxValue,value));
        Assert.Equal(1+254*schema.Size,encoded.Data.Length);Assert.Equal(254,encoded.Data.Span[0]);
        EqualSkills(value,CoopActorFieldCodec.DecodeField(schema.Group,encoded).Value);
        Assert.Throws<InvalidDataException>(() => SkillValue(kind,255));
        var bytes=new byte[1+255*schema.Size];bytes[0]=255;
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeField(schema.Group,new(schema.Id,1,bytes)));
    }

    [Fact]
    public void SkillListValuesOwnTheirCollectionsAndRejectNullRecords()
    {
        var commands=new[] { SkillCommand };var results=new[] { SkillResult };var cooldowns=new[] { SkillCooldown };
        var a=new CoopSkillCommandsValue(commands);var b=new CoopSkillResultsValue(results);var c=new CoopSkillCooldownsValue(cooldowns);
        commands[0]=SkillCommand with { SkillId=1 };results[0]=SkillResult with { IsSuccess=false };cooldowns[0]=SkillCooldown with { SkillCd=0 };
        Assert.Equal(SkillCommand,Assert.Single(a.Commands));Assert.Equal(SkillResult,Assert.Single(b.Results));Assert.Equal(SkillCooldown,Assert.Single(c.Cooldowns));
        Assert.Throws<NotSupportedException>(() => ((IList<CoopSkillCommand>)a.Commands)[0]=commands[0]);
        Assert.Throws<InvalidDataException>(() => new CoopSkillCommandsValue(new CoopSkillCommand[] { null! }));
        Assert.Throws<InvalidDataException>(() => new CoopSkillResultsValue(new CoopSkillResult[] { null! }));
        Assert.Throws<InvalidDataException>(() => new CoopSkillCooldownsValue(new CoopSkillCooldown[] { null! }));
        int visits=0;
        IEnumerable<CoopSkillCommand> Infinite() { while(true) { visits++;yield return SkillCommand; } }
        Assert.Throws<InvalidDataException>(() => new CoopSkillCommandsValue(Infinite()));Assert.Equal(255,visits);
    }

    public static IEnumerable<object[]> SkillFloatComponents()
    {
        foreach(int kind in new[] {0,1})
            foreach(int offset in new[] {0,4,16,20,24}) yield return new object[] {kind,offset};
        yield return new object[] {2,4};
    }

    [Theory]
    [MemberData(nameof(SkillFloatComponents))]
    public void EverySkillFloatRejectsNanAndInfinities(int kind,int offset)
    {
        var schema=SkillSchema(kind);
        foreach(float value in new[] {float.NaN,float.PositiveInfinity,float.NegativeInfinity})
        {
            var bytes=Hex(schema.Hex);System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(1+offset),value);
            Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeField(schema.Group,new(schema.Id,1,bytes)));
            var command=offset switch
            {
                0 => SkillCommand with { Direction=new(value,-2) },4 => SkillCommand with { Direction=new(1,value) },
                16 => SkillCommand with { Range=value },20 => SkillCommand with { MoveDirection=new(value,-.75f) },
                _ => SkillCommand with { MoveDirection=new(.25f,value) }
            };
            CoopActorValue bad=kind switch
            {
                0 => new CoopSkillCommandsValue(new[] {command}),
                1 => new CoopSkillResultsValue(new[] {new CoopSkillResult(command.Direction,command.SkillId,command.Level,command.Range,command.MoveDirection,command.GirlIndex,true,false)}),
                _ => new CoopSkillCooldownsValue(new[] {SkillCooldown with { SkillCd=value }})
            };
            Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.EncodeField(schema.Group,new(schema.Id,1,bad)));
        }
    }

    [Theory]
    [InlineData(32)]
    [InlineData(33)]
    public void SkillResultFlagsRequireCanonicalBooleans(int offset)
    {
        var bytes=Hex(SkillResultHex);bytes[1+offset]=2;
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeField(CoopActorGroup.Player,new(6,1,bytes)));
    }

    [Fact]
    public void SkillCooldownDictionaryRejectsDuplicateKeys()
    {
        Assert.Throws<InvalidDataException>(() => new CoopSkillCooldownsValue(new[] {SkillCooldown,SkillCooldown with { GirlIndex=0 }}));
        var bytes=Hex(SkillCooldownHex);var duplicate=new byte[] {2}.Concat(bytes[1..]).Concat(bytes[1..]).ToArray();
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeField(CoopActorGroup.Player,new(11,1,duplicate)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void SkillFieldsRequireCorrectGroupShapeAndOuterVersion(int kind)
    {
        var schema=SkillSchema(kind);
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.EncodeField(schema.Group,new(schema.Id,1,new CoopIntValue(100))));
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.EncodeField(schema.Group,new(schema.Id,0,SkillValue(kind))));
        Assert.Throws<InvalidDataException>(() => CoopActorFieldCodec.DecodeField(schema.Group,new(schema.Id,0,Hex(schema.Hex))));
    }

    [Fact]
    public void SkillWireIntegersRemainSignedAndDirectionsAreNotRepaired()
    {
        var command=new CoopSkillCommand(new(-1.5f,2.5f),int.MinValue,int.MaxValue,-1,new(3,4),-1,int.MinValue);
        var encoded=CoopActorFieldCodec.EncodeField(CoopActorGroup.Local,new(7,1,new CoopSkillCommandsValue(new[] {command})));
        var decoded=Assert.IsType<CoopSkillCommandsValue>(CoopActorFieldCodec.DecodeField(CoopActorGroup.Local,encoded).Value);
        Assert.Equal(command,Assert.Single(decoded.Commands)); // Schema compatibility, not approval of these gameplay values.
    }

    [Fact]
    public void SkillMalformedSamplesHaveBoundedDeterministicFailures()
    {
        var random=new Random(20261029);
        for(int kind=0;kind<3;kind++)
        {
            var schema=SkillSchema(kind);
            for(int n=0;n<2000;n++)
            {
                var bytes=new byte[random.Next(0,200)];random.NextBytes(bytes);
                try
                {
                    var field=CoopActorFieldCodec.DecodeField(schema.Group,new(schema.Id,1,bytes));
                    Assert.Equal(bytes,CoopActorFieldCodec.EncodeField(schema.Group,field).Data.ToArray());
                }
                catch(InvalidDataException) { }
            }
        }
    }

    [Fact]
    public void SkillInputDoesNotAuthorizeResultsCooldownsOrAnotherPlayer()
    {
        var rooms=new CoopTransportRooms();var tickets=LoadRoom(rooms);
        var packet=new CoopStatusPacket(1,0,new[] {new CoopStatusField(7,1,Hex(SkillCommandHex))});
        Assert.False(rooms.Handle(Frame(tickets[0],Cmd(28,(packet with { Entity=1 }).Encode())),"peer0",out _));
        Assert.False(rooms.Handle(Frame(tickets[0],Cmd(28,new CoopStatusPacket(2,0,new[] {new CoopStatusField(6,1,Hex(SkillResultHex))}).Encode())),"peer0",out _));
        Assert.False(rooms.Handle(Frame(tickets[0],Cmd(28,new CoopStatusPacket(2,0,new[] {new CoopStatusField(11,1,Hex(SkillCooldownHex))}).Encode())),"peer0",out _));
        Assert.Empty(rooms.TakeInputs(7));Assert.Empty(rooms.PendingState(7));
        Assert.True(rooms.Handle(Frame(tickets[0],Cmd(28,packet.Encode())),"peer0",out _));
        var input=CoopActorFieldCodec.DecodeInput(Assert.Single(rooms.TakeInputs(7)));
        EqualSkills(SkillValue(0),Assert.Single(input.Status.Fields).Value);Assert.Empty(rooms.PendingState(7));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SkillInputResultsAndCooldownsUseRealTransportWithoutAutomaticExecution(bool udp)
    {
        var rooms=new CoopTransportRooms();var ticket=Reserve(rooms,7,101)[0];
        await using var host=new CoopTransportServer(rooms);await using var tcp=new TcpTestPeer();
        using var datagram=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
        if(udp)datagram.Connect(IPAddress.Loopback,host.Port);else await tcp.Client.ConnectAsync(IPAddress.Loopback,host.Port);
        async Task Send(CoopFrame frame)
        { if(udp)await datagram.SendAsync(CoopFrameCodec.Encode(frame,CoopFrameDirection.ClientToServer));else await tcp.Send(frame); }
        async Task<CoopFrame> Read()
        {
            if(!udp)return await tcp.Read();using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            return CoopFrameCodec.DecodeDatagram((await datagram.ReceiveAsync(timeout.Token)).Buffer,CoopFrameDirection.ServerToClient);
        }
        await Send(Ready(ticket));await Eventually(()=>rooms.Snapshot(7)!.Phase==CoopLoadingPhase.ClientsReady);
        await host.PermitLoadingAsync(7);await Read();await Send(Loaded(ticket));await Read();
        var packet=new CoopStatusPacket(1,ticket.Index,new[] {new CoopStatusField(7,1,Hex(SkillCommandHex))});
        await Send(Frame(ticket,Cmd(28,packet.Encode()),Cmd(28,packet.Encode())));
        await Eventually(()=>rooms.Snapshot(7)!.PendingInputs==1);
        var input=CoopActorFieldCodec.DecodeInput(Assert.Single(rooms.TakeInputs(7)));Assert.Equal(101ul,input.RoleId);
        EqualSkills(SkillValue(0),Assert.Single(input.Status.Fields).Value);Assert.Empty(rooms.PendingState(7));
        var state=CoopActorFieldCodec.Encode(new(CoopActorGroup.Player,ticket.Index,new[]
        {new CoopActorField(6,5,SkillValue(1)),new CoopActorField(11,5,SkillValue(2))}));
        rooms.PublishState(7,state);await host.SendPendingStateAsync(7);
        var delivered=CoopActorFieldCodec.Decode(CoopStatusPacket.Decode(Assert.Single((await Read()).Commands).Body.Span));
        EqualSkills(SkillValue(1),delivered.Fields.Single(f=>f.Id==6).Value);EqualSkills(SkillValue(2),delivered.Fields.Single(f=>f.Id==11).Value);
        await Send(Frame(ticket,Ack(state.StatusId,5),Cmd(10)));await Read();Assert.Empty(rooms.PendingState(7));
    }
}
