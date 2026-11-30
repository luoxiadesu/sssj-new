using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace SssjServer.Core.Cooperative;

public enum CoopActorGroup : byte { Damage = 0, Local = 1, Player = 2 }
public enum CoopDamageField : byte { MoveDirection = 1, Position = 3, Rotation = 4, HitPoints = 5 }
public enum CoopLocalField : byte
{
    MoveDirection = 1, AttackDirection = 2, AutoController = 3, AutoSkill = 4,
    StillAutoAttackAim = 5, BaseInfo = 6, CastSkill = 7, LookOther = 8, SkipCg = 10, MovePosition = 11, Emotion = 12
}
public enum CoopPlayerField : byte { Shield = 1, Online = 2, ClientVersion = 3, CastSkillResult = 6, Cooldowns = 11 }

public abstract record CoopActorValue;
public sealed record CoopVectorValue(Vector3 Value) : CoopActorValue;
public sealed record CoopRotationValue(Quaternion Value) : CoopActorValue;
public sealed record CoopIntValue(int Value) : CoopActorValue;
public sealed record CoopUIntValue(uint Value) : CoopActorValue;
public sealed record CoopBoolValue(bool Value) : CoopActorValue;
public sealed record CoopByteValue(byte Value) : CoopActorValue;
public sealed record CoopShortValue(short Value) : CoopActorValue;
public sealed record CoopAimValue(Vector3 Direction, bool IsAttacking) : CoopActorValue;
public sealed record CoopBaseInfoValue(int GraphicsSetting, int BattleGroupId, string SystemHardware) : CoopActorValue;
public sealed record CoopSkipCgValue(int StateIndex, byte PlayerIndex) : CoopActorValue;
public sealed record CoopShieldValue(float Current, int Maximum) : CoopActorValue;
public sealed record CoopActorField(byte Id, uint Version, CoopActorValue Value);
public sealed record CoopActorStatus(CoopActorGroup Group, ushort Entity, IReadOnlyList<CoopActorField> Fields);
public sealed record CoopActorInput(ulong RoomId, ulong RoleId, byte Index, CoopActorStatus Status);

/// <summary>
/// Native field schema for a subset of Local/Player/Damage status, not a simulation.
/// See docs/coop-actor-fields.md for source addresses and unsupported fields.
/// Client position, skill IDs and other decoded values remain untrusted requests.
/// </summary>
public static partial class CoopActorFieldCodec
{
    private enum Shape { Vector, Rotation, Int, UInt, Bool, Byte, Short, Aim, BaseInfo, SkipCg, Shield, SkillCommands, SkillResults, SkillCooldowns }
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int MaxFieldDataLength = CoopFrameCodec.MaxPayloadLength - 17;

    private static void CheckGroup(CoopActorGroup group)
    {
        if (group is not (CoopActorGroup.Damage or CoopActorGroup.Local or CoopActorGroup.Player))
            throw new NotSupportedException("Actor codec does not interpret room or global state");
    }

    private static Shape FieldShape(CoopActorGroup group, byte field) => (group, field) switch
    {
        (CoopActorGroup.Damage, 1 or 3) or (CoopActorGroup.Local, 1 or 11) => Shape.Vector,
        (CoopActorGroup.Damage, 4) => Shape.Rotation,
        (CoopActorGroup.Damage, 5) => Shape.Int,
        (CoopActorGroup.Local, 4) or (CoopActorGroup.Player, 3) => Shape.UInt,
        (CoopActorGroup.Local, 3 or 5) => Shape.Bool,
        (CoopActorGroup.Local, 8) or (CoopActorGroup.Player, 2) => Shape.Byte,
        (CoopActorGroup.Local, 12) => Shape.Short,
        (CoopActorGroup.Local, 2) => Shape.Aim,
        (CoopActorGroup.Local, 6) => Shape.BaseInfo,
        (CoopActorGroup.Local, 10) => Shape.SkipCg,
        (CoopActorGroup.Local, 7) => Shape.SkillCommands,
        (CoopActorGroup.Player, 1) => Shape.Shield,
        (CoopActorGroup.Player, 6) => Shape.SkillResults,
        (CoopActorGroup.Player, 11) => Shape.SkillCooldowns,
        _ => throw new NotSupportedException($"Unrecovered cooperative field {group}/{field}")
    };

    public static CoopActorStatus Decode(CoopStatusPacket packet)
    {
        // Reuse the transport's complete packet validation and own the input buffers.
        var owned = CoopStatusPacket.Decode(packet.Encode());
        var group = (CoopActorGroup)owned.Group;
        CheckGroup(group);
        return new(group, owned.Entity, Array.AsReadOnly(owned.Fields.Select(f => DecodeField(group, f)).ToArray()));
    }

    /// <summary>Only call with a transport-authenticated queue item; this does not authenticate a network peer.</summary>
    public static CoopActorInput DecodeInput(CoopAuthenticatedInput input)
    {
        if (input.RoomId == 0 || input.RoleId == 0 || input.Index > 2
            || input.Status.Group != (byte)CoopActorGroup.Local || input.Status.Entity != input.Index)
            throw new InvalidDataException("Local input identity does not match its transport ticket");
        var status = Decode(input.Status);
        if (status.Fields.Any(f => f.Value is CoopSkipCgValue skip && skip.PlayerIndex != input.Index))
            throw new InvalidDataException("Skip-CG input names another player");
        return new(input.RoomId, input.RoleId, input.Index, status);
    }

    public static CoopStatusPacket Encode(CoopActorStatus status)
    {
        CheckGroup(status.Group);
        var packet = new CoopStatusPacket((byte)status.Group, status.Entity,
            Array.AsReadOnly(status.Fields.Select(f => EncodeField(status.Group, f)).ToArray()));
        _ = packet.Encode(); // Includes duplicate fields and full wire-size limits.
        return packet;
    }

    public static CoopActorField DecodeField(CoopActorGroup group, CoopStatusField field)
    {
        if (field.Version == 0) throw new InvalidDataException("Changed actor fields require a nonzero version");
        var data = field.Data.Span;
        if (data.Length > MaxFieldDataLength) throw new InvalidDataException("Oversized actor field");
        Shape shape = FieldShape(group, field.Id);
        int size = shape switch
        {
            Shape.Vector => 12, Shape.Rotation => 16, Shape.Int or Shape.UInt => 4,
            Shape.Bool or Shape.Byte => 1, Shape.Short => 2, Shape.Aim => 13,
            Shape.SkipCg => 5, Shape.Shield => 8, _ => -1
        };
        if (size >= 0 && data.Length != size) throw new InvalidDataException("Incorrect actor field length");
        CoopActorValue value = shape switch
        {
            Shape.Vector => new CoopVectorValue(ReadVector(data)),
            Shape.Rotation => new CoopRotationValue(new Quaternion(ReadFloat(data), ReadFloat(data[4..]), ReadFloat(data[8..]), ReadFloat(data[12..]))),
            Shape.Int => new CoopIntValue(BinaryPrimitives.ReadInt32LittleEndian(data)),
            Shape.UInt => new CoopUIntValue(BinaryPrimitives.ReadUInt32LittleEndian(data)),
            Shape.Bool => new CoopBoolValue(ReadBool(data[0])),
            Shape.Byte => new CoopByteValue(data[0]),
            Shape.Short => new CoopShortValue(BinaryPrimitives.ReadInt16LittleEndian(data)),
            Shape.Aim => new CoopAimValue(ReadVector(data), ReadBool(data[12])),
            Shape.BaseInfo => ReadBaseInfo(data),
            Shape.SkipCg => new CoopSkipCgValue(BinaryPrimitives.ReadInt32LittleEndian(data), data[4]),
            Shape.Shield => new CoopShieldValue(ReadFloat(data), BinaryPrimitives.ReadInt32LittleEndian(data[4..])),
            Shape.SkillCommands => ReadSkillCommands(data),
            Shape.SkillResults => ReadSkillResults(data),
            Shape.SkillCooldowns => ReadSkillCooldowns(data),
            _ => throw new NotSupportedException()
        };
        return new(field.Id, field.Version, value);
    }

    public static CoopStatusField EncodeField(CoopActorGroup group, CoopActorField field)
    {
        if (field.Version == 0) throw new InvalidDataException("Changed actor fields require a nonzero version");
        Shape shape = FieldShape(group, field.Id);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Utf8, leaveOpen: true);
        switch (shape, field.Value)
        {
            case (Shape.Vector, CoopVectorValue v): WriteVector(writer, v.Value); break;
            case (Shape.Rotation, CoopRotationValue v):
                WriteFloat(writer, v.Value.X); WriteFloat(writer, v.Value.Y); WriteFloat(writer, v.Value.Z); WriteFloat(writer, v.Value.W); break;
            case (Shape.Int, CoopIntValue v): writer.Write(v.Value); break;
            case (Shape.UInt, CoopUIntValue v): writer.Write(v.Value); break;
            case (Shape.Bool, CoopBoolValue v): writer.Write(v.Value); break;
            case (Shape.Byte, CoopByteValue v): writer.Write(v.Value); break;
            case (Shape.Short, CoopShortValue v): writer.Write(v.Value); break;
            case (Shape.Aim, CoopAimValue v): WriteVector(writer, v.Direction); writer.Write(v.IsAttacking); break;
            case (Shape.BaseInfo, CoopBaseInfoValue v):
                if (v.SystemHardware is null || Utf8.GetByteCount(v.SystemHardware) > MaxFieldDataLength)
                    throw new InvalidDataException("Oversized or missing hardware description");
                writer.Write(v.GraphicsSetting); writer.Write(v.BattleGroupId); writer.Write(v.SystemHardware); break;
            case (Shape.SkipCg, CoopSkipCgValue v): writer.Write(v.StateIndex); writer.Write(v.PlayerIndex); break;
            case (Shape.Shield, CoopShieldValue v): WriteFloat(writer, v.Current); writer.Write(v.Maximum); break;
            case (Shape.SkillCommands, CoopSkillCommandsValue v): WriteSkillCommands(writer, v.Commands); break;
            case (Shape.SkillResults, CoopSkillResultsValue v): WriteSkillResults(writer, v.Results); break;
            case (Shape.SkillCooldowns, CoopSkillCooldownsValue v): WriteSkillCooldowns(writer, v.Cooldowns); break;
            default: throw new InvalidDataException("Actor value does not match the native field type");
        }
        if (stream.Length > MaxFieldDataLength) throw new InvalidDataException("Oversized actor field");
        return new(field.Id, field.Version, stream.ToArray());
    }

    private static CoopBaseInfoValue ReadBaseInfo(ReadOnlySpan<byte> data)
    {
        if (data.Length < 9) throw new InvalidDataException("Truncated base info");
        // BinaryWriter.Write(string): 7-bit encoded UTF-8 byte count, not character count.
        uint length = 0;
        int offset = 8;
        for (int i = 0; i < 5; i++)
        {
            if (offset >= data.Length) throw new InvalidDataException("Truncated string length");
            byte part = data[offset++];
            if (i == 4 && part > 7) throw new InvalidDataException("Invalid string length");
            length |= (uint)(part & 0x7f) << (7*i);
            if ((part & 0x80) == 0)
            {
                if (length != data.Length - offset) throw new InvalidDataException("Incorrect base info string length");
                try { return new(BinaryPrimitives.ReadInt32LittleEndian(data), BinaryPrimitives.ReadInt32LittleEndian(data[4..]), Utf8.GetString(data[offset..])); }
                catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid hardware description UTF-8", e); }
            }
        }
        throw new InvalidDataException("Invalid string length");
    }

    private static bool ReadBool(byte value) => value switch
    { 0 => false, 1 => true, _ => throw new InvalidDataException("Noncanonical actor boolean") };
    private static float ReadFloat(ReadOnlySpan<byte> data)
    {
        float value = BinaryPrimitives.ReadSingleLittleEndian(data);
        if (!float.IsFinite(value)) throw new InvalidDataException("Nonfinite actor number");
        return value;
    }
    private static Vector3 ReadVector(ReadOnlySpan<byte> data) => new(ReadFloat(data), ReadFloat(data[4..]), ReadFloat(data[8..]));
    private static void WriteFloat(BinaryWriter writer, float value)
    {
        if (!float.IsFinite(value)) throw new InvalidDataException("Nonfinite actor number");
        writer.Write(value);
    }
    private static void WriteVector(BinaryWriter writer, Vector3 value)
    { WriteFloat(writer, value.X); WriteFloat(writer, value.Y); WriteFloat(writer, value.Z); }
}
