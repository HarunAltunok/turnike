using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Turnike.Core.Security;

/// <summary>
/// İmzalı QR'ın içeriği (Master 12.4). Kısa alan adları QR'ı küçük tutar. Kişisel veri taşınmaz: yalnız bilet ve kod
/// kimliği, kapsam ve zaman. Bilet kimliği değişmez; kod kimliği her basımda yenidir ve tek başına iptal edilebilir.
/// </summary>
public sealed record SignedTicketClaims(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("iss")] string Issuer,
    [property: JsonPropertyName("aud")] string Audience,
    [property: JsonPropertyName("ten")] string TenantId,
    [property: JsonPropertyName("exh")] string ExhibitionId,
    [property: JsonPropertyName("tkt")] string TicketId,
    [property: JsonPropertyName("cid")] string CodeId,
    [property: JsonPropertyName("iat")] long IssuedAt,
    [property: JsonPropertyName("nbf")] long NotBefore,
    [property: JsonPropertyName("exp")] long Expires,
    [property: JsonPropertyName("days")] IReadOnlyList<string> Days,
    [property: JsonPropertyName("grp")] IReadOnlyList<string> Groups);

/// <summary>
/// Doğrulayan kutuya önceden dağıtılan açık anahtar ve verenin yetki kapsamı. <see cref="PublicKey"/> base64 SPKI (DER).
/// <see cref="NotBefore"/>/<see cref="NotAfter"/> üretim penceresidir (iat bu aralıkta olmalı). Emekli anahtar yeni üretim
/// yapmaz ama mevcut biletleri doğrular; iptal edilmiş anahtarla imzalı hiçbir kod kabul edilmez.
/// Boş <see cref="GateGroups"/> veya <see cref="Days"/> "kısıt yok" demektir.
/// </summary>
public sealed record SigningKeyDto(
    string Kid,
    string Issuer,
    string PublicKey,
    string Status,
    DateTimeOffset? NotBefore,
    DateTimeOffset? NotAfter,
    IReadOnlyList<string> GateGroups,
    IReadOnlyList<string> Days)
{
    public static class Statuses
    {
        public const string Active = "active";
        public const string Retired = "retired";
        public const string Revoked = "revoked";
    }
}

public enum SignedQrStatus
{
    /// <summary>Bu profile ait değil; olağan liste araması yapılır.</summary>
    NotSigned,
    Valid,

    /// <summary>Bu profile ait ama geçersiz. Genel harici kod aramasına düşmez (Master 12.4).</summary>
    Invalid,

    /// <summary>İmza geçerli ama biletin süresi dolmuş veya henüz başlamamış.</summary>
    OutsideValidity,
}

public sealed record SignedQrResult(SignedQrStatus Status, string? Error, SignedTicketClaims? Claims, SigningKeyDto? Key)
{
    public static readonly SignedQrResult NotSigned = new(SignedQrStatus.NotSigned, null, null, null);

    public static SignedQrResult Invalid(string error, SigningKeyDto? key = null, SignedTicketClaims? claims = null) =>
        new(SignedQrStatus.Invalid, error, claims, key);
}

/// <summary>
/// JWS Compact, sabit ES256 (RFC 7515/7518, RFC 8725). Algoritma ve anahtar mesajdan seçilmez: başlıkta yalnız
/// <c>alg</c>, <c>kid</c>, <c>typ</c> bulunabilir; <c>jku</c>, <c>jwk</c>, <c>x5u</c>, <c>crit</c> gibi alanlar reddedilir.
/// </summary>
public static class SignedQr
{
    public const string Type = "turnike-ticket+jws";
    public const string Algorithm = "ES256";
    public const int ProfileVersion = 1;
    public const string DefaultAudience = "turnike-edge";
    private const int MaxIdLength = 128;

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Sign(SignedTicketClaims claims, string kid, ECDsa privateKey)
    {
        ArgumentNullException.ThrowIfNull(claims);
        ArgumentNullException.ThrowIfNull(privateKey);
        if (privateKey.KeySize != 256)
        {
            throw new ArgumentException("ES256 için P-256 anahtarı gerekir.", nameof(privateKey));
        }

        var header = JsonSerializer.SerializeToUtf8Bytes(new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["alg"] = Algorithm,
            ["kid"] = kid,
            ["typ"] = Type,
        }, Options);
        var payload = JsonSerializer.SerializeToUtf8Bytes(claims, Options);
        var signingInput = Base64Url.EncodeToString(header) + "." + Base64Url.EncodeToString(payload);
        var sig = privateKey.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return signingInput + "." + Base64Url.EncodeToString(sig);
    }

    /// <summary>Kodun bu profile ait olup olmadığı: üç parça ve başlıkta <c>typ</c> = <see cref="Type"/>.</summary>
    public static bool LooksSigned(string code, out string? kid)
    {
        kid = null;
        var header = TryHeader(code);
        if (header is null)
        {
            return false;
        }

        using var doc = header;
        var root = doc.RootElement;
        if (!root.TryGetProperty("typ", out var typ) || typ.ValueKind != JsonValueKind.String || typ.GetString() != Type)
        {
            return false;
        }

        kid = root.TryGetProperty("kid", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        return true;
    }

    private static JsonDocument? TryHeader(string code)
    {
        if (code.Length < 10 || code.Length > 4096)
        {
            return null;
        }

        var dot = code.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || code.Count(c => c == '.') != 2)
        {
            return null;
        }

        try
        {
            var bytes = Base64Url.DecodeFromChars(code.AsSpan(0, dot));
            var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                return null;
            }

            return doc;
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Doğrulama için önceden hazırlanmış anahtar kümesi. Anahtarlar yalnız liste/yapılandırmadan gelir.</summary>
    public sealed class Verifier : IDisposable
    {
        private readonly Dictionary<string, (SigningKeyDto Key, ECDsa? Ecdsa)> _keys = new(StringComparer.Ordinal);

        /// <param name="keys">Aynı kid birden çok kez gelirse iptal edilmiş olan kazanır (liste yapılandırmadaki anahtarı iptal edebilir).</param>
        public Verifier(IEnumerable<SigningKeyDto> keys, string audience = DefaultAudience, TimeSpan? maxClockSkew = null)
        {
            Audience = audience;
            MaxClockSkew = maxClockSkew ?? TimeSpan.FromMinutes(2);
            foreach (var k in keys)
            {
                if (_keys.TryGetValue(k.Kid, out var existing))
                {
                    if (existing.Key.Status == SigningKeyDto.Statuses.Revoked)
                    {
                        continue;
                    }

                    existing.Ecdsa?.Dispose();
                }

                ECDsa? ecdsa = null;
                if (k.Status != SigningKeyDto.Statuses.Revoked)
                {
                    ecdsa = ECDsa.Create();
                    ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(k.PublicKey), out _);
                    if (ecdsa.KeySize != 256)
                    {
                        ecdsa.Dispose();
                        throw new ArgumentException($"İmza anahtarı {k.Kid} P-256 değil.");
                    }
                }

                _keys[k.Kid] = (k, ecdsa);
            }
        }

        public string Audience { get; }

        public TimeSpan MaxClockSkew { get; }

        public int Count => _keys.Count;

        public IReadOnlyCollection<SigningKeyDto> Keys => _keys.Values.Select(v => v.Key).ToList();

        public SignedQrResult Verify(string code, string tenantId, string exhibitionId, DateTimeOffset now)
        {
            if (!LooksSigned(code, out _))
            {
                return SignedQrResult.NotSigned;
            }

            var parts = code.Split('.');
            Dictionary<string, JsonElement>? header;
            try
            {
                header = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Base64Url.DecodeFromChars(parts[0]));
            }
            catch (Exception e) when (e is FormatException or JsonException)
            {
                return SignedQrResult.Invalid("malformed");
            }

            if (header is null || header.Keys.Any(k => k is not ("alg" or "kid" or "typ")))
            {
                return SignedQrResult.Invalid("header_fields");
            }

            if (!header.TryGetValue("alg", out var alg) || alg.ValueKind != JsonValueKind.String || alg.GetString() != Algorithm)
            {
                return SignedQrResult.Invalid("alg");
            }

            if (!header.TryGetValue("kid", out var kidEl) || kidEl.ValueKind != JsonValueKind.String
                || !_keys.TryGetValue(kidEl.GetString()!, out var entry))
            {
                return SignedQrResult.Invalid("unknown_key");
            }

            if (entry.Key.Status == SigningKeyDto.Statuses.Revoked || entry.Ecdsa is null)
            {
                return SignedQrResult.Invalid("key_revoked", entry.Key);
            }

            byte[] sig;
            try
            {
                sig = Base64Url.DecodeFromChars(parts[2]);
            }
            catch (FormatException)
            {
                return SignedQrResult.Invalid("malformed", entry.Key);
            }

            if (sig.Length != 64 || !entry.Ecdsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), sig,
                    HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                return SignedQrResult.Invalid("signature", entry.Key);
            }

            // İmza doğrulandıktan sonra içerik okunur (imzasız veriyi yorumlamamak için).
            SignedTicketClaims? c;
            try
            {
                c = JsonSerializer.Deserialize<SignedTicketClaims>(Base64Url.DecodeFromChars(parts[1]), Options);
            }
            catch (Exception e) when (e is FormatException or JsonException)
            {
                return SignedQrResult.Invalid("malformed", entry.Key);
            }

            if (c is null || c.Issuer is null || c.Audience is null || c.TenantId is null || c.ExhibitionId is null
                || string.IsNullOrEmpty(c.TicketId) || string.IsNullOrEmpty(c.CodeId) || c.Days is null || c.Groups is null
                || c.TicketId.Length > MaxIdLength || c.CodeId.Length > MaxIdLength)
            {
                return SignedQrResult.Invalid("malformed", entry.Key);
            }

            var key = entry.Key;
            string? error = c.Version != ProfileVersion ? "version"
                : c.Issuer != key.Issuer ? "issuer"
                : c.Audience != Audience ? "audience"
                : c.TenantId != tenantId ? "tenant"
                : c.ExhibitionId != exhibitionId ? "exhibition"
                : null;
            if (error is not null)
            {
                return SignedQrResult.Invalid(error, key, c);
            }

            var iat = DateTimeOffset.FromUnixTimeSeconds(c.IssuedAt);
            if (iat > now + MaxClockSkew)
            {
                return SignedQrResult.Invalid("issued_in_future", key, c);
            }

            // iat saniye çözünürlüğünde; anahtar sınırları da saniyeye indirilerek karşılaştırılır (aynı saniyede üretilen anahtar ve kod).
            if ((key.NotBefore is { } nb && c.IssuedAt < nb.ToUnixTimeSeconds()) || (key.NotAfter is { } na && c.IssuedAt > na.ToUnixTimeSeconds()))
            {
                // Anahtar bu tarihte üretim yetkisine sahip değildi.
                return SignedQrResult.Invalid("key_not_valid_at_issue", key, c);
            }

            if (c.NotBefore > c.Expires)
            {
                return SignedQrResult.Invalid("malformed", key, c);
            }

            // Veren kendisine tanınandan fazla hak üretemez: boş küme "hepsi" demek olduğundan kısıtlı anahtar boş küme veremez.
            if (key.GateGroups.Count > 0 && (c.Groups.Count == 0 || c.Groups.Any(g => !key.GateGroups.Contains(g, StringComparer.Ordinal))))
            {
                return SignedQrResult.Invalid("scope_groups", key, c);
            }

            if (key.Days.Count > 0 && (c.Days.Count == 0 || c.Days.Any(d => !key.Days.Contains(d, StringComparer.Ordinal))))
            {
                return SignedQrResult.Invalid("scope_days", key, c);
            }

            foreach (var d in c.Days)
            {
                if (!DateOnly.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                {
                    return SignedQrResult.Invalid("malformed", key, c);
                }
            }

            if (now + MaxClockSkew < DateTimeOffset.FromUnixTimeSeconds(c.NotBefore) || now - MaxClockSkew > DateTimeOffset.FromUnixTimeSeconds(c.Expires))
            {
                return new SignedQrResult(SignedQrStatus.OutsideValidity, "time_window", c, key);
            }

            return new SignedQrResult(SignedQrStatus.Valid, null, c, key);
        }

        public void Dispose()
        {
            foreach (var (_, e) in _keys.Values)
            {
                e?.Dispose();
            }

            _keys.Clear();
        }
    }

    /// <summary>Yeni P-256 anahtar çifti: (base64 SPKI açık anahtar, base64 PKCS#8 özel anahtar).</summary>
    public static (string PublicKey, string PrivateKey) NewKeyPair()
    {
        using var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (Convert.ToBase64String(k.ExportSubjectPublicKeyInfo()), Convert.ToBase64String(k.ExportPkcs8PrivateKey()));
    }

    public static ECDsa ImportPrivateKey(string pkcs8Base64)
    {
        var k = ECDsa.Create();
        k.ImportPkcs8PrivateKey(Convert.FromBase64String(pkcs8Base64), out _);
        return k;
    }

    /// <summary>Anahtar kimliği: açık anahtarın SHA-256 özetinin ilk 16 hanesi (çakışma ve tahmin derdi yok).</summary>
    public static string KeyIdFor(string publicKeyBase64) =>
        "k-" + Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(publicKeyBase64)))[..16];
}
