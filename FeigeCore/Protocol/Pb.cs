using System.IO.Compression;
using System.Text;

namespace FeigeCore.Protocol;

/// <summary>Minimal protobuf wire-format writer/reader (no schema).</summary>
public sealed class PbWriter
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

public readonly record struct PbField(int Number, int WireType, ulong Varint, ReadOnlyMemory<byte> Data)
{
    public string Text => Encoding.UTF8.GetString(Data.Span);
}

public static class Pb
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

    /// <summary>
    /// 解压 Frontier pbbp2 外层帧载荷（支持 __lz4 / lz4 裸块压缩与 gzip，单帧上限 4 MiB 防畸形包膨胀）。
    /// </summary>
    public static ReadOnlyMemory<byte> DecompressPayload(ReadOnlyMemory<byte> payload, string encoding, int maxOutputBytes = 4 * 1024 * 1024)
    {
        if (payload.IsEmpty) return payload;
        if (encoding.Contains("lz4", StringComparison.OrdinalIgnoreCase))
            return Lz4Decompress(payload.Span, maxOutputBytes);
        if (encoding.Contains("gzip", StringComparison.OrdinalIgnoreCase) ||
            (encoding.Length > 0 && payload.Length >= 2 && payload.Span[0] == 0x1F && payload.Span[1] == 0x8B))
            return GzipDecompress(payload, maxOutputBytes);
        return payload;
    }

    public static byte[] Lz4Decompress(ReadOnlySpan<byte> src, int maxOutputBytes = 4 * 1024 * 1024)
    {
        if (src.IsEmpty) return [];
        var dst = new List<byte>(Math.Min(maxOutputBytes, Math.Max(256, src.Length * 3)));
        var i = 0;
        while (i < src.Length)
        {
            int token = src[i++];
            int litLen = token >> 4;
            if (litLen == 15)
            {
                byte b;
                do
                {
                    if (i >= src.Length) throw new FormatException("truncated lz4 literal length");
                    b = src[i++];
                    litLen += b;
                    if (litLen > maxOutputBytes) throw new FormatException("lz4 literal too large");
                } while (b == 255);
            }
            if (litLen < 0 || i + litLen > src.Length || dst.Count + litLen > maxOutputBytes)
                throw new FormatException("bad lz4 literal bounds");
            for (var k = 0; k < litLen; k++) dst.Add(src[i++]);
            if (i >= src.Length) break;

            if (i + 2 > src.Length) throw new FormatException("truncated lz4 offset");
            int offset = src[i++] | (src[i++] << 8);
            if (offset <= 0 || offset > dst.Count) throw new FormatException("bad lz4 offset");

            int matchLen = (token & 0x0F) + 4;
            if ((token & 0x0F) == 15)
            {
                byte b;
                do
                {
                    if (i >= src.Length) throw new FormatException("truncated lz4 match length");
                    b = src[i++];
                    matchLen += b;
                    if (dst.Count + matchLen > maxOutputBytes) throw new FormatException("lz4 output too large");
                } while (b == 255);
            }
            if (dst.Count + matchLen > maxOutputBytes) throw new FormatException("lz4 output too large");
            int matchPos = dst.Count - offset;
            for (var k = 0; k < matchLen; k++) dst.Add(dst[matchPos + k]);
        }
        return dst.ToArray();
    }

    private static byte[] GzipDecompress(ReadOnlyMemory<byte> src, int maxOutputBytes)
    {
        using var input = new MemoryStream(src.ToArray());
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buf = new byte[8192];
        int read;
        while ((read = gz.Read(buf, 0, buf.Length)) > 0)
        {
            if (output.Length + read > maxOutputBytes) throw new FormatException("gzip output too large");
            output.Write(buf, 0, read);
        }
        return output.ToArray();
    }
}
