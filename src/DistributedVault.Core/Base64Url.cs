using System.Text;

namespace DistributedVault.Core;

public static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> bytes)
    {
        var value = Convert.ToBase64String(bytes);
        return value.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static string Encode(string text) => Encode(Encoding.UTF8.GetBytes(text));

    public static byte[] DecodeBytes(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => string.Empty };
        return Convert.FromBase64String(padded);
    }

    public static string Decode(string value) => Encoding.UTF8.GetString(DecodeBytes(value));
}
