using System.Text;

namespace FeigeListener;

/// <summary>Minimal protobuf wire-format writer/reader (no schema).</summary>
internal sealed class PbWriter
{
    private readonly MemoryStream buffer = new();

    private void Raw(ulong v)
    {
        while (v >= 0x80) { buffer.WriteByte((byte)(v | 0x80)); v >>= 7; }
        buffer.WriteByte((byte)v);
    }

    public PbWriter Varint(int field, ulong value) { Raw((ulong)field << 3); Raw(value); return this; }

    public PbWriter Bytes(int field, ReadOnlySpan<byte> value)
    {
        Raw(((ulong)field << 3) | 2); Raw((ulong)value.Length); buffer.Write(value); return this;
    }

    public PbWriter Str(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));
    public PbWriter Msg(int field, PbWriter inner) => Bytes(field, inner.ToArray());
    public PbWriter Kv(int field, string key, string value) => Msg(field, new PbWriter().Str(1, key).Str(2, value));
    public byte[] ToArray() => buffer.ToArray();
}

internal readonly record struct PbField(int Number, int WireType, ulong Varint, ReadOnlyMemory<byte> Data)
{
    public string Text => Encoding.UTF8.GetString(Data.Span);
}

internal static class Pb
{
    public static List<PbField> Parse(ReadOnlyMemory<byte> data)
    {
        var list = new List<PbField>();
        var span = data.Span;
        var i = 0;
        while (i < span.Length)
        {
            var key = ReadVarint(span, ref i);
            var field = (int)(key >> 3);
            var wire = (int)(key & 7);
            switch (wire)
            {
                case 0: list.Add(new(field, 0, ReadVarint(span, ref i), default)); break;
                case 2:
                    var len = (int)ReadVarint(span, ref i);
                    if (len < 0 || i + len > span.Length) throw new FormatException("bad length");
                    list.Add(new(field, 2, 0, data.Slice(i, len))); i += len; break;
                case 1: list.Add(new(field, 1, 0, data.Slice(i, 8))); i += 8; break;
                case 5: list.Add(new(field, 5, 0, data.Slice(i, 4))); i += 4; break;
                default: throw new FormatException($"wire type {wire}");
            }
        }
        return list;
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> s, ref int i)
    {
        ulong r = 0; var shift = 0;
        while (true)
        {
            if (i >= s.Length) throw new FormatException("truncated varint");
            var b = s[i++];
            r |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return r;
            shift += 7;
        }
    }

    public static PbField? First(this List<PbField> fields, int number)
    {
        foreach (var f in fields) if (f.Number == number) return f;
        return null;
    }

    /// <summary>Reads repeated {1:key, 2:value} entries.</summary>
    public static Dictionary<string, string> Map(this List<PbField> fields, int number)
    {
        var map = new Dictionary<string, string>();
        foreach (var f in fields)
        {
            if (f.Number != number || f.WireType != 2) continue;
            try
            {
                var kv = Parse(f.Data);
                var k = kv.First(1)?.Text;
                if (k != null) map[k] = kv.First(2)?.Text ?? "";
            }
            catch (FormatException) { }
        }
        return map;
    }
}
