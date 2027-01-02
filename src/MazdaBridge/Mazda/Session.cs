using System.Security.Cryptography;
using System.Text;

namespace MazdaBridge.Mazda;

internal sealed class Session
{
    public Guid DeviceId { get; init; } = Guid.NewGuid();
    public string PrivateKey { get; init; } = CreateKey();
    public string? Token { get; set; }
    public string? RefreshToken { get; set; }
    public string? ExpiredReason { get; set; }
    public DateTimeOffset? RetryAfter { get; set; }
    public DateTimeOffset? ReloginRetryAfter { get; set; }
    public DateTimeOffset? OtpRetry { get; set; }
    public Dictionary<string, Guid> Vehicles { get; init; } = [];

    private static string CreateKey()
    {
        using var key = RSA.Create(2048);
        return Convert.ToBase64String(key.ExportPkcs8PrivateKey());
    }

    internal RSA OpenKey()
    {
        var key = RSA.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(PrivateKey), out _);
        return key;
    }
}

internal static class WireCrypto
{
    private const string ServerKey = "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAkyhr43cBPTJ3jLiYsmbUwUp74cMJIOju5vqVzgtuK63Q99qV6iVT8wN5cXlyMtWI2mfOmhIao/fUN821im69MfOHsWXdqQEo5e9v654GPw+bju0pCphEPtD1I0VcyS34QkAu04urSun2U1q3Dr2OICLVWSnLa+01ioKxkaB0D209zXcls2eFQpvRAWm7xxVsoqzSwqp+neu5quOpn+eO/bW0TxcSQ8VZcDEUvadRTLSR0eOWgRuHIBiD2RGqPIPzKCm5A14q1qhxUZ8U0pmYe0Sx7eMy4RVe2iW7fnjc6pxTUMBkercSL26mevYouuCKqyie+LVQAtGa29RMl/lyiwIDAQAB";
    internal static string Encode(byte[] data) =>
        Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks).Replace("\r", "") + "\n";

    internal static string Encrypt(string text, string publicKey = ServerKey)
    {
        using var key = RSA.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        return Encode(Encoding.UTF8.GetBytes(text).Chunk(245)
            .SelectMany(block => key.Encrypt(block, RSAEncryptionPadding.Pkcs1)).ToArray());
    }

    internal static string Sign(Dictionary<string, object> fields, RSA key)
    {
        var pairs = fields.Where(x => x.Key is not ("sign" or "command" or "class"))
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => x.Key + "=" + (x.Value is bool flag ? flag.ToString().ToLowerInvariant()
                : Convert.ToString(x.Value, System.Globalization.CultureInfo.InvariantCulture)));
        return Encode(key.SignData(Encoding.UTF8.GetBytes(string.Join('&', pairs)),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }
}
