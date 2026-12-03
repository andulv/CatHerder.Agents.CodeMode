using System.Buffers.Binary;
using System.Text;
using Wasmtime;

namespace CatHerder.Agents.CodeMode.Djs;

// Pinned djs ABI 18 and layout from upstream 21eda41a0258f8a9501971e0ecf0936f5e5fecdc.
// Only JSON strings cross the host boundary. Do not treat this as a general heap decoder.
internal enum DjsOp
{
    AbiVersion = 0, BaseCodedPointer = 5, Staging = 7, OutPointer = 8, OutLength = 9,
    NewVm = 13, ArenaPointer = 16, ArenaLength = 17, Compile = 19,
    NewSyncHostFunction = 24, NewAsyncHostFunction = 25, DecodeWire = 27, HandleBits = 30, FreeHandle = 31,
    Display = 32, Call = 33, Run = 34, FuelUsed = 35, SetNow = 36, Abort = 41,
    Result = 42, Outcome = 43, HostCall = 44, HostCallInfo = 45, NewHostCalls = 46, PromiseState = 48, Resolve = 49
}

internal sealed class DjsAbi(Function dispatch, Memory memory, int maxChars)
{
    public const int Version = 18;
    private const int LayoutHash = 948751899;
    private const int HeapMagic = 5458500;
    private const uint StringTag = 0xfff80008;

    public int Op(DjsOp op, int a = 0, int b = 0, int c = 0, int d = 0, int e = 0,
        int f = 0, double t = 0) => (int)dispatch.Invoke((int)op, a, b, c, d, e, f, t)!;

    public void Write(int address, ReadOnlySpan<byte> data)
    {
        if (address <= 0) throw new DjsException(DjsErrorKind.Sandbox, "Invalid guest memory address.");
        data.CopyTo(memory.GetSpan(address, data.Length));
    }

    public void Stage(ReadOnlySpan<byte> data)
        => Write(Op(DjsOp.Staging, data.Length), data);

    public byte[] Out(int maxBytes)
    {
        var pointer = Op(DjsOp.OutPointer);
        var length = Op(DjsOp.OutLength);
        if (length < 0 || length > maxBytes)
            throw new DjsException(DjsErrorKind.Limit, "Guest output exceeds the bridge limit.");
        return length == 0 ? [] : memory.GetSpan(pointer, length).ToArray();
    }

    public string ErrorText() => Encoding.UTF8.GetString(Out(checked(maxChars * 4)));

    public void CheckLayout(int vm)
    {
        var arena = Arena(vm);
        if (arena.Length < 96 || Word(arena, 8) != HeapMagic || Word(arena, 12) != LayoutHash)
            throw new DjsException(DjsErrorKind.Sandbox, "Unsupported djs heap layout.");
    }

    public string ReadHandleString(int vm, int handle)
    {
        Op(DjsOp.HandleBits, vm, handle);
        var bits = Out(8);
        if (bits.Length != 8) throw InvalidValue();
        return ReadString(vm, Word(bits, 0), unchecked((uint)Word(bits, 4)));
    }

    public string ReadString(int vm, int offset, uint tag)
    {
        if (tag != StringTag) throw InvalidValue();
        // No guest calls while a view into the arena is live.
        var arena = Arena(vm);
        if (offset < 0 || offset > arena.Length - 16) throw InvalidValue();
        var expected = Word(arena, offset + 8);
        if (expected < 0 || expected > maxChars)
            throw new DjsException(DjsErrorKind.Limit, "Guest message exceeds the character limit.");
        var result = new StringBuilder(expected);
        var pending = new Stack<int>();
        pending.Push(offset);
        var visits = 0;
        while (pending.TryPop(out var cell))
        {
            if (++visits > 2L * maxChars + 1024 || cell < 0 || cell > arena.Length - 16)
                throw InvalidValue();
            var kind = arena[cell];
            var count = Word(arena, cell + 8);
            if (count < 0 || count > maxChars) throw InvalidValue();
            switch (kind)
            {
                case 2: // Str8
                case 3: // Str16
                    AppendFlat(arena, result, cell, 0, count);
                    break;
                case 4: // Rope
                    var flags = BinaryPrimitives.ReadUInt16LittleEndian(arena.Slice(cell + 2, 2));
                    var left = Word(arena, checked(cell + 16));
                    if ((flags & 4) != 0) // append rope
                        AppendFlat(arena, result, left, 0, count);
                    else if ((flags & 2) != 0) // flattened rope
                        pending.Push(left);
                    else
                    {
                        pending.Push(Word(arena, checked(cell + 20)));
                        pending.Push(left);
                    }
                    break;
                case 22: // Slice of a flat one-byte string
                    AppendFlat(arena, result, Word(arena, checked(cell + 16)),
                        Word(arena, checked(cell + 20)), count);
                    break;
                default:
                    throw InvalidValue();
            }
        }
        if (result.Length != expected) throw InvalidValue();
        return result.ToString();
    }

    private void AppendFlat(ReadOnlySpan<byte> arena, StringBuilder result, int cell, int start, int count)
    {
        if (cell < 0 || cell > arena.Length - 16 || start < 0 || count < 0 ||
            count > maxChars - result.Length || arena[cell] is not (2 or 3))
            throw InvalidValue();
        var width = arena[cell] == 2 ? 1 : 2;
        var units = Word(arena, cell + 8);
        if (units < 0 || start > units || count > units - start) throw InvalidValue();
        var data = arena.Slice(checked(cell + 16 + start * width), checked(count * width));
        if (width == 1)
            result.Append(Encoding.Latin1.GetString(data));
        else
        {
            // Preserve UTF-16 code units, including unpaired surrogates.
            for (var i = 0; i < data.Length; i += 2)
                result.Append((char)BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(i, 2)));
        }
    }

    private Span<byte> Arena(int vm)
    {
        var ptr = Op(DjsOp.ArenaPointer, vm);
        var length = Op(DjsOp.ArenaLength, vm);
        return memory.GetSpan(ptr, length);
    }

    public int DecodeString(int vm, string value)
    {
        if (value.Length > maxChars)
            throw new DjsException(DjsErrorKind.Limit, "Host message exceeds the character limit.");
        // DJW v1 STR_UTF16: exact UTF-16 units, including lone surrogates.
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(new byte[] { 0x44, 0x4a, 0x57, 1, 0x11 });
        writer.Write7BitEncodedInt(value.Length);
        foreach (var ch in value) writer.Write((ushort)ch);
        writer.Flush();
        var bytes = stream.ToArray();
        Stage(bytes);
        var handle = Op(DjsOp.DecodeWire, vm, bytes.Length);
        if (handle <= 0) throw new DjsException(DjsErrorKind.Sandbox, "Wire decode failed: " + ErrorText());
        return handle;
    }

    public static int Word(ReadOnlySpan<byte> bytes, int offset)
        {
        if (offset < 0 || offset > bytes.Length - 4) throw InvalidValue();
        return BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(offset, 4));
    }

    private static DjsException InvalidValue()
        => new(DjsErrorKind.Sandbox, "Invalid djs string or heap value.");

    public static byte[] ReadCustomSection(byte[] wasm, string name)
    {
        using var stream = new MemoryStream(wasm, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        if (reader.ReadUInt32() != 0x6d736100u || reader.ReadUInt32() != 1u)
            throw new InvalidDataException("Invalid WASM header.");
        while (stream.Position < stream.Length)
        {
            var kind = reader.ReadByte();
            var size = reader.Read7BitEncodedInt();
            var end = checked(stream.Position + size);
            if (size < 0 || end > stream.Length) throw new InvalidDataException("Invalid WASM section.");
            if (kind == 0)
            {
                var length = reader.Read7BitEncodedInt();
                if (length < 0 || length > end - stream.Position)
                    throw new InvalidDataException("Invalid WASM custom section.");
                if (Encoding.UTF8.GetString(reader.ReadBytes(length)) == name)
                    return reader.ReadBytes(checked((int)(end - stream.Position)));
            }
            stream.Position = end;
        }
        throw new InvalidDataException($"Missing WASM custom section {name}.");
    }
}
