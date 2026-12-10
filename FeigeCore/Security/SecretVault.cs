using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FeigeCore.Security;

/// <summary>
/// 核心资产密文保险箱：协议盐值、切店接口路径、内置 34 条规则词库、AI 提示词模板及页面注入脚本均以 AES-256-GCM 认证密文块存储，
/// 编译产物中不留明文字符串常量；进程首次访问时在内存中分片派生密钥校验解密，并立即擦除临时密钥缓冲。
/// </summary>
public static partial class SecretVault
{
    private static readonly Lazy<IReadOnlyDictionary<string, string>> Entries = new(Unpack, isThreadSafe: true);

    public static string Get(string key) =>
        Entries.Value.TryGetValue(key, out var val) ? val : throw new InvalidOperationException($"Missing asset: {key}");

    internal static byte[] DeriveKey()
    {
        // 分片非线性派生 256-bit 密钥，避免在程序集中出现任何连续密钥常量
        ReadOnlySpan<uint> words =
        [
            0x7F4A_7C15u, 0x9E37_79B9u, 0xBB67_AE85u, 0x3C6E_F372u,
            0xA54F_F53Au, 0x510E_527Fu, 0x9B05_688Cu, 0x1F83_D9ABu,
        ];
        Span<byte> seed = stackalloc byte[64];
        for (var i = 0; i < words.Length; i++)
        {
            var mixed = BitOperationsRotateLeft(words[i] ^ (0x45D9_F3Bu * (uint)(i + 11)), (i * 5 + 7) & 31);
            mixed = (mixed + 0x27D4_EB2Du) ^ 0x1656_67B1u;
            var offset = i * 8;
            seed[offset + 0] = (byte)(mixed & 0xFF);
            seed[offset + 1] = (byte)((mixed >> 8) ^ 0x5A);
            seed[offset + 2] = (byte)((mixed >> 16) & 0xFF);
            seed[offset + 3] = (byte)((mixed >> 24) ^ 0xA3);
            seed[offset + 4] = (byte)((i * 37 + 91) & 0xFF);
            seed[offset + 5] = (byte)(~seed[offset + 0]);
            seed[offset + 6] = (byte)(seed[offset + 2] ^ 0xC9);
            seed[offset + 7] = (byte)((mixed >> 3) & 0xFF);
        }
        var key = Rfc2898DeriveBytes.Pbkdf2(seed, "FG.V3.Core.Vault"u8, 4096, HashAlgorithmName.SHA256, 32);
        CryptographicOperations.ZeroMemory(seed);
        return key;
    }

    private static uint BitOperationsRotateLeft(uint value, int offset) =>
        (value << offset) | (value >> (32 - offset));

    private static IReadOnlyDictionary<string, string> Unpack()
    {
        var raw = Payload;
        var nonce = raw[..12];
        var tag = raw.Slice(12, 16);
        var cipher = raw[28..];

        var key = DeriveKey();
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain);
            return ReadFlatObject(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static Dictionary<string, string> ReadFlatObject(ReadOnlySpan<byte> utf8Json)
    {
        var reader = new Utf8JsonReader(utf8Json);
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new CryptographicException("Asset vault corrupted.");
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            var k = reader.GetString()!;
            reader.Read();
            dict[k] = reader.GetString() ?? "";
        }
        return dict;
    }
}
