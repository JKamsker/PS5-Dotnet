using System.Buffers.Binary;
using System.Text;

namespace ConformanceWeb;

/// <summary>
/// The MessagePack subset needed to speak SignalR's binary framing by hand (Blazor's "blazorpack" protocol):
/// varint length prefixes, and values decoded as null/bool/long/double/string/byte[]/object?[]/map.
/// </summary>
static class MiniMsgPack
{
    /// <summary>Marker for an empty map (SignalR message headers).</summary>
    public static readonly object EmptyMap = new();

    public static byte[] Frame(params object?[] message)
    {
        var body = new MemoryStream();
        Write(body, message);
        var framed = new MemoryStream();
        // SignalR binary framing: 7-bit varint length prefix.
        for (uint len = (uint)body.Length; ; len >>= 7)
        {
            byte b = (byte)(len & 0x7f);
            if (len >= 0x80)
            {
                framed.WriteByte((byte)(b | 0x80));
                continue;
            }
            framed.WriteByte(b);
            break;
        }
        body.WriteTo(framed);
        return framed.ToArray();
    }

    /// <summary>Length of the next framed message in <paramref name="buffer"/>, or false if it is incomplete.</summary>
    public static bool TryReadFrame(ReadOnlySpan<byte> buffer, out int headerLength, out int bodyLength)
    {
        headerLength = bodyLength = 0;
        int length = 0;
        for (int i = 0; i < Math.Min(5, buffer.Length); i++)
        {
            length |= (buffer[i] & 0x7f) << (7 * i);
            if ((buffer[i] & 0x80) == 0)
            {
                headerLength = i + 1;
                bodyLength = length;
                return buffer.Length >= headerLength + bodyLength;
            }
        }
        return false;
    }

    static void Write(Stream s, object? value)
    {
        switch (value)
        {
            case null:
                s.WriteByte(0xc0);
                break;
            case bool b:
                s.WriteByte(b ? (byte)0xc3 : (byte)0xc2);
                break;
            case int i:
                WriteInt(s, i);
                break;
            case long l:
                WriteInt(s, l);
                break;
            case string str:
                WriteString(s, str);
                break;
            case object?[] array:
                WriteHeader(s, array.Length, 0x90, 0xdc, 0xdd);
                foreach (var item in array)
                    Write(s, item);
                break;
            case var _ when ReferenceEquals(value, EmptyMap):
                s.WriteByte(0x80);
                break;
            default:
                throw new NotSupportedException($"msgpack: {value.GetType().Name}");
        }
    }

    static void WriteInt(Stream s, long v)
    {
        Span<byte> buf = stackalloc byte[9];
        if (v is >= 0 and <= 0x7f)
        {
            s.WriteByte((byte)v);
        }
        else if (v is >= int.MinValue and <= int.MaxValue)
        {
            buf[0] = 0xd2;
            BinaryPrimitives.WriteInt32BigEndian(buf[1..], (int)v);
            s.Write(buf[..5]);
        }
        else
        {
            buf[0] = 0xd3;
            BinaryPrimitives.WriteInt64BigEndian(buf[1..], v);
            s.Write(buf);
        }
    }

    static void WriteString(Stream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length < 32)
            s.WriteByte((byte)(0xa0 | bytes.Length));
        else
            WriteHeader(s, bytes.Length, null, 0xda, 0xdb, str8: true);
        s.Write(bytes);
    }

    static void WriteHeader(Stream s, int length, int? fixPrefix, byte code16, byte code32, bool str8 = false)
    {
        Span<byte> buf = stackalloc byte[5];
        if (fixPrefix is { } prefix && length < 16)
        {
            s.WriteByte((byte)(prefix | length));
        }
        else if (str8 && length < 256)
        {
            s.WriteByte(0xd9);
            s.WriteByte((byte)length);
        }
        else if (length < 65536)
        {
            buf[0] = code16;
            BinaryPrimitives.WriteUInt16BigEndian(buf[1..], (ushort)length);
            s.Write(buf[..3]);
        }
        else
        {
            buf[0] = code32;
            BinaryPrimitives.WriteUInt32BigEndian(buf[1..], (uint)length);
            s.Write(buf);
        }
    }

    public static object? Read(ReadOnlySpan<byte> s, ref int pos)
    {
        byte b = s[pos++];
        if (b <= 0x7f) return (long)b;
        if (b >= 0xe0) return (long)(sbyte)b;
        if ((b & 0xf0) == 0x80) return ReadMap(s, ref pos, b & 0x0f);
        if ((b & 0xf0) == 0x90) return ReadArray(s, ref pos, b & 0x0f);
        if ((b & 0xe0) == 0xa0) return ReadString(s, ref pos, b & 0x1f);
        return b switch
        {
            0xc0 => null,
            0xc2 => false,
            0xc3 => true,
            0xc4 => ReadBytes(s, ref pos, Take(s, ref pos, 1)),
            0xc5 => ReadBytes(s, ref pos, Take(s, ref pos, 2)),
            0xc6 => ReadBytes(s, ref pos, Take(s, ref pos, 4)),
            0xc7 => ReadExt(s, ref pos, Take(s, ref pos, 1)),
            0xc8 => ReadExt(s, ref pos, Take(s, ref pos, 2)),
            0xc9 => ReadExt(s, ref pos, Take(s, ref pos, 4)),
            0xca => (double)BinaryPrimitives.ReadSingleBigEndian(Slice(s, ref pos, 4)),
            0xcb => BinaryPrimitives.ReadDoubleBigEndian(Slice(s, ref pos, 8)),
            0xcc => (long)Take(s, ref pos, 1),
            0xcd => (long)Take(s, ref pos, 2),
            0xce => (long)Take(s, ref pos, 4),
            0xcf => (long)BinaryPrimitives.ReadUInt64BigEndian(Slice(s, ref pos, 8)),
            0xd0 => (long)(sbyte)Slice(s, ref pos, 1)[0],
            0xd1 => (long)BinaryPrimitives.ReadInt16BigEndian(Slice(s, ref pos, 2)),
            0xd2 => (long)BinaryPrimitives.ReadInt32BigEndian(Slice(s, ref pos, 4)),
            0xd3 => BinaryPrimitives.ReadInt64BigEndian(Slice(s, ref pos, 8)),
            0xd4 => ReadExt(s, ref pos, 1),
            0xd5 => ReadExt(s, ref pos, 2),
            0xd6 => ReadExt(s, ref pos, 4),
            0xd7 => ReadExt(s, ref pos, 8),
            0xd8 => ReadExt(s, ref pos, 16),
            0xd9 => ReadString(s, ref pos, Take(s, ref pos, 1)),
            0xda => ReadString(s, ref pos, Take(s, ref pos, 2)),
            0xdb => ReadString(s, ref pos, Take(s, ref pos, 4)),
            0xdc => ReadArray(s, ref pos, Take(s, ref pos, 2)),
            0xdd => ReadArray(s, ref pos, Take(s, ref pos, 4)),
            0xde => ReadMap(s, ref pos, Take(s, ref pos, 2)),
            0xdf => ReadMap(s, ref pos, Take(s, ref pos, 4)),
            _ => throw new InvalidDataException($"msgpack: unknown type byte 0x{b:x2} at {pos - 1}"),
        };
    }

    static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> s, ref int pos, int count)
    {
        var slice = s.Slice(pos, count);
        pos += count;
        return slice;
    }

    static int Take(ReadOnlySpan<byte> s, ref int pos, int width)
    {
        var bytes = Slice(s, ref pos, width);
        return width switch
        {
            1 => bytes[0],
            2 => BinaryPrimitives.ReadUInt16BigEndian(bytes),
            _ => checked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes)),
        };
    }

    static string ReadString(ReadOnlySpan<byte> s, ref int pos, int length) => Encoding.UTF8.GetString(Slice(s, ref pos, length));

    static byte[] ReadBytes(ReadOnlySpan<byte> s, ref int pos, int length) => Slice(s, ref pos, length).ToArray();

    static byte[] ReadExt(ReadOnlySpan<byte> s, ref int pos, int length)
    {
        pos++; // ext type
        return ReadBytes(s, ref pos, length);
    }

    static object?[] ReadArray(ReadOnlySpan<byte> s, ref int pos, int count)
    {
        var items = new object?[count];
        for (int i = 0; i < count; i++)
            items[i] = Read(s, ref pos);
        return items;
    }

    static List<KeyValuePair<object?, object?>> ReadMap(ReadOnlySpan<byte> s, ref int pos, int count)
    {
        var map = new List<KeyValuePair<object?, object?>>(count);
        for (int i = 0; i < count; i++)
        {
            var key = Read(s, ref pos);
            map.Add(new(key, Read(s, ref pos)));
        }
        return map;
    }
}
