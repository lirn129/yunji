using System.Numerics;
using System.Text;

namespace Yunji.Core.Crypto;

/// <summary>
/// Bitcoin 字母表 Base58。用于身份串、邀请串与账号 ID。
/// </summary>
public static class Base58
{
    private const string Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
    private static readonly sbyte[] ReverseMap = BuildReverseMap();

    private static sbyte[] BuildReverseMap()
    {
        var map = new sbyte[128];
        Array.Fill(map, (sbyte)-1);
        for (var i = 0; i < Alphabet.Length; i++) map[Alphabet[i]] = (sbyte)i;
        return map;
    }

    public static string Encode(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return string.Empty;

        var zeros = 0;
        while (zeros < data.Length && data[zeros] == 0) zeros++;

        var input = new BigInteger(data, isUnsigned: true, isBigEndian: true);
        var sb = new StringBuilder(zeros + 44);
        while (input > BigInteger.Zero)
        {
            input = BigInteger.DivRem(input, 58, out var rem);
            sb.Append(Alphabet[(int)rem]);
        }
        for (var i = 0; i < zeros; i++) sb.Append('1');

        var chars = sb.ToString().ToCharArray();
        Array.Reverse(chars);
        return new string(chars);
    }

    public static byte[] Decode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0) return [];

        var zeros = 0;
        while (zeros < value.Length && value[zeros] == '1') zeros++;

        var num = BigInteger.Zero;
        foreach (var c in value)
        {
            if (c >= 128 || ReverseMap[c] < 0)
                throw new FormatException($"非法 Base58 字符: '{c}'");
            num = num * 58 + ReverseMap[c];
        }

        var body = num.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (zeros == 0) return body;

        var result = new byte[zeros + body.Length];
        body.CopyTo(result, zeros);
        return result;
    }

    public static bool TryDecode(string? value, out byte[] bytes)
    {
        try
        {
            bytes = value is null ? [] : Decode(value);
            return value is not null;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }
}
