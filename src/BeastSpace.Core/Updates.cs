using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace BeastSpace.Core;

/// <summary>Описание выпуска (update.json). Подпись охватывает и версию, и хеш: чужой или старый файл под новым номером не пройдёт.</summary>
public sealed record UpdateManifest(string Version, string Sha256, string Signature)
{
    /// <summary>Возвращает описание, только если его подписал владелец ключа из сертификата.</summary>
    public static UpdateManifest? Parse(string json, byte[] certificate)
    {
        try
        {
            if (JsonSerializer.Deserialize<UpdateManifest>(json, JsonSerializerOptions.Web) is not { Version: not null, Sha256.Length: 64, Signature: not null } m) return null;
            if (!System.Version.TryParse(m.Version, out var v) || v.ToString(3) != m.Version) return null;
            using var cert = X509CertificateLoader.LoadCertificate(certificate);
            using var key = cert.GetRSAPublicKey();
            byte[] text = Encoding.ASCII.GetBytes($"BeastSpace|{m.Version}|{m.Sha256}");
            return key!.VerifyData(text, Convert.FromBase64String(m.Signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1) ? m : null;
        }
        catch (Exception e) when (e is JsonException or FormatException or CryptographicException or ArgumentException) { return null; }
    }

    public bool IsNewerThan(Version current) => System.Version.Parse(Version) > new Version(current.Major, current.Minor, Math.Max(0, current.Build));
}
