using System.Buffers.Binary;
using System.Numerics;

namespace SssjServer.Core.Cooperative;

// Fields are requests or trusted backend output according to their status group.
// Native per-record Version/EndTime/HasSend bookkeeping is not on the wire.
public sealed record CoopSkillCommand(Vector2 Direction, int SkillId, int Level, float Range,
    Vector2 MoveDirection, int GirlIndex, int SyncVersion);
public sealed record CoopSkillResult(Vector2 Direction, int SkillId, int Level, float Range,
    Vector2 MoveDirection, int GirlIndex, bool IsSuccess, bool IsAuto);
public sealed record CoopSkillCooldown(int SkillId, float SkillCd, int CurrentUseCount, int GirlIndex, int SyncVersion);

public sealed record CoopSkillCommandsValue : CoopActorValue
{
    public IReadOnlyList<CoopSkillCommand> Commands { get; }
    public CoopSkillCommandsValue(IEnumerable<CoopSkillCommand> commands) => Commands = CoopActorFieldCodec.OwnSkills(commands);
}
public sealed record CoopSkillResultsValue : CoopActorValue
{
    public IReadOnlyList<CoopSkillResult> Results { get; }
    public CoopSkillResultsValue(IEnumerable<CoopSkillResult> results) => Results = CoopActorFieldCodec.OwnSkills(results);
}
public sealed record CoopSkillCooldownsValue : CoopActorValue
{
    public IReadOnlyList<CoopSkillCooldown> Cooldowns { get; }
    public CoopSkillCooldownsValue(IEnumerable<CoopSkillCooldown> cooldowns)
    {
        Cooldowns = CoopActorFieldCodec.OwnSkills(cooldowns);
        if (Cooldowns.Select(c => c.SkillId).Distinct().Count() != Cooldowns.Count)
            throw new InvalidDataException("Duplicate skill cooldown key");
    }
}

public static partial class CoopActorFieldCodec
{
    // Native writers test count == 254 before writing another record, but increment
    // the count before that branch. Limit valid lists to 254 instead of reproducing
    // the native 255-count/254-record overflow. This is a defensive local limit.
    public const int MaxSkillEntries = 254;

    internal static IReadOnlyList<T> OwnSkills<T>(IEnumerable<T> values) where T : class
    {
        ArgumentNullException.ThrowIfNull(values);
        var copy = values.Take(MaxSkillEntries + 1).ToArray();
        if (copy.Length > MaxSkillEntries || copy.Any(v => v is null))
            throw new InvalidDataException("Invalid skill list count or null record");
        return Array.AsReadOnly(copy);
    }

    private static int SkillCount(ReadOnlySpan<byte> data, int entrySize)
    {
        if (data.IsEmpty || data[0] > MaxSkillEntries || data.Length != 1 + data[0] * entrySize)
            throw new InvalidDataException("Incorrect skill list count or length");
        return data[0];
    }
    private static Vector2 ReadVector2(ReadOnlySpan<byte> data) => new(ReadFloat(data), ReadFloat(data[4..]));
    private static int ReadInt(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);

    private static CoopSkillCommandsValue ReadSkillCommands(ReadOnlySpan<byte> data)
    {
        int count = SkillCount(data, 36);
        var entries = new CoopSkillCommand[count];
        for (int i = 0; i < count; i++)
        {
            var entry = data.Slice(1+i*36, 36);
            entries[i] = new(ReadVector2(entry), ReadInt(entry, 8), ReadInt(entry, 12), ReadFloat(entry[16..]),
                ReadVector2(entry[20..]), ReadInt(entry, 28), ReadInt(entry, 32));
        }
        return new(entries);
    }
    private static CoopSkillResultsValue ReadSkillResults(ReadOnlySpan<byte> data)
    {
        int count = SkillCount(data, 34);
        var entries = new CoopSkillResult[count];
        for (int i = 0; i < count; i++)
        {
            var entry = data.Slice(1+i*34, 34);
            entries[i] = new(ReadVector2(entry), ReadInt(entry, 8), ReadInt(entry, 12), ReadFloat(entry[16..]),
                ReadVector2(entry[20..]), ReadInt(entry, 28), ReadBool(entry[32]), ReadBool(entry[33]));
        }
        return new(entries);
    }
    private static CoopSkillCooldownsValue ReadSkillCooldowns(ReadOnlySpan<byte> data)
    {
        int count = SkillCount(data, 20);
        var entries = new CoopSkillCooldown[count];
        for (int i = 0; i < count; i++)
        {
            var entry = data.Slice(1+i*20, 20);
            entries[i] = new(ReadInt(entry, 0), ReadFloat(entry[4..]), ReadInt(entry, 8), ReadInt(entry, 12), ReadInt(entry, 16));
        }
        return new(entries);
    }

    private static void WriteVector2(BinaryWriter writer, Vector2 value)
    { WriteFloat(writer, value.X); WriteFloat(writer, value.Y); }
    private static void WriteSkillBase(BinaryWriter writer, Vector2 direction, int skillId, int level, float range, Vector2 move, int girl)
    {
        WriteVector2(writer, direction); writer.Write(skillId); writer.Write(level); WriteFloat(writer, range);
        WriteVector2(writer, move); writer.Write(girl);
    }
    private static void WriteSkillCommands(BinaryWriter writer, IReadOnlyList<CoopSkillCommand> entries)
    {
        writer.Write((byte)entries.Count);
        foreach (var entry in entries)
        {
            WriteSkillBase(writer, entry.Direction, entry.SkillId, entry.Level, entry.Range, entry.MoveDirection, entry.GirlIndex);
            writer.Write(entry.SyncVersion);
        }
    }
    private static void WriteSkillResults(BinaryWriter writer, IReadOnlyList<CoopSkillResult> entries)
    {
        writer.Write((byte)entries.Count);
        foreach (var entry in entries)
        {
            WriteSkillBase(writer, entry.Direction, entry.SkillId, entry.Level, entry.Range, entry.MoveDirection, entry.GirlIndex);
            writer.Write(entry.IsSuccess); writer.Write(entry.IsAuto);
        }
    }
    private static void WriteSkillCooldowns(BinaryWriter writer, IReadOnlyList<CoopSkillCooldown> entries)
    {
        writer.Write((byte)entries.Count);
        foreach (var entry in entries)
        {
            writer.Write(entry.SkillId); WriteFloat(writer, entry.SkillCd); writer.Write(entry.CurrentUseCount);
            writer.Write(entry.GirlIndex); writer.Write(entry.SyncVersion);
        }
    }
}
