using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace NeonLedger.Webhooks;

/// <summary>
/// How a delivery proves where it came from. The header is
/// <c>t=&lt;unix seconds&gt;,v1=&lt;hex&gt;</c>, where the hex is HMAC-SHA256 of
/// <c>&lt;t&gt;.&lt;body&gt;</c> under the subscription's secret. The timestamp is signed
/// with the body so a receiver can refuse an old request that someone captured and sent again.
/// </summary>
public static class WebhookSignature
{
    public const string Header = "Neon-Ledger-Signature";

    public static string Sign(string secret, DateTimeOffset now, string body)
    {
        var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{body}"));
        return $"t={timestamp},v1={Convert.ToHexStringLower(mac)}";
    }
}
