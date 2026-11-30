using System.Buffers.Binary;

namespace SssjServer.Core.Cooperative;

public sealed record CoopStatusField(byte Id, uint Version, ReadOnlyMemory<byte> Data);
public sealed record CoopStatusPacket(byte Group, ushort Entity, IReadOnlyList<CoopStatusField> Fields)
{
    // Online.StatusEntity.GetStatusId, native 0x19ac5e0 (group << 26 | entity).
    public int StatusId => (Group << 26) | Entity;

    public byte[] Encode()
    {
        if (Group > 4 || Fields.Count > byte.MaxValue || Fields.Select(f => f.Id).Distinct().Count() != Fields.Count)
            throw new ArgumentException("Invalid cooperative status fields");
        long size = 6L + Fields.Sum(f => 7L + f.Data.Length);
        // Leave space for the server command header, including when carried over UDP.
        if (size > CoopFrameCodec.MaxPayloadLength - 4) throw new ArgumentException("Oversized cooperative status");
        var bytes = new byte[(int)size];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)size);
        bytes[2] = Group;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(3), Entity);
        bytes[5] = (byte)Fields.Count;
        int offset = 6;
        foreach (var field in Fields)
        {
            int length = 7 + field.Data.Length;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), (ushort)length);
            bytes[offset + 2] = field.Id;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 3), field.Version);
            field.Data.Span.CopyTo(bytes.AsSpan(offset + 7));
            offset += length;
        }
        return bytes;
    }

    /// <summary>Online.MessageSyncStatus (28) body. Parses lengths only; does not trust or apply client state.</summary>
    public static CoopStatusPacket Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 6 || BinaryPrimitives.ReadUInt16LittleEndian(bytes) != bytes.Length)
            throw new InvalidDataException("Invalid cooperative status packet length");
        byte group = bytes[2];
        if (group > 4) throw new InvalidDataException("Unknown cooperative status group");
        ushort entity = BinaryPrimitives.ReadUInt16LittleEndian(bytes[3..]);
        int count = bytes[5], offset = 6;
        var fields = new List<CoopStatusField>(count);
        var ids = new HashSet<byte>();
        for (int i = 0; i < count; i++)
        {
            if (bytes.Length - offset < 7) throw new InvalidDataException("Truncated cooperative status field");
            int length = BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
            if (length < 7 || length > bytes.Length - offset) throw new InvalidDataException("Invalid cooperative status field length");
            byte id = bytes[offset + 2];
            if (!ids.Add(id)) throw new InvalidDataException("Duplicate cooperative status field");
            fields.Add(new CoopStatusField(id, BinaryPrimitives.ReadUInt32LittleEndian(bytes[(offset+3)..]),
                bytes.Slice(offset + 7, length - 7).ToArray()));
            offset += length;
        }
        if (offset != bytes.Length) throw new InvalidDataException("Trailing cooperative status bytes");
        return new(group, entity, fields.AsReadOnly());
    }
}
