using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace LocalCloud.Server;

/// <summary>Body of POST /api/devices/login; Core sends {"Id":"<DEVICEID>"}.</summary>
public record DeviceLoginRequest(string Id);

/// <summary>Meadow.Cloud's DeviceLoginResponseMessage (serialized camelCase, as ASP.NET does).</summary>
public record DeviceLoginResponse(string EncryptedKey, string EncryptedToken, string Iv);

public record DeviceClaims(string DeviceId, string OrgId, DateTimeOffset ExpiresOn);

/// <summary>
/// Issues and validates device JWTs the way Meadow.Cloud does, with a local RSA signing key
/// (stored at {DataDirectory}/keys/jwt-signing.pem) instead of Azure Key Vault.
/// </summary>
public class TokenService
{
    private readonly RSA _signingKey;
    private readonly string _keyId;
    private readonly LocalCloudOptions _options;

    public TokenService(IOptions<LocalCloudOptions> options, ILogger<TokenService> logger)
    {
        _options = options.Value;
        var dir = Path.Combine(_options.DataDirectory, "keys");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "jwt-signing.pem");

        _signingKey = RSA.Create();
        if (File.Exists(path))
        {
            _signingKey.ImportFromPem(File.ReadAllText(path));
        }
        else
        {
            _signingKey = RSA.Create(2048);
            File.WriteAllText(path, _signingKey.ExportPkcs8PrivateKeyPem());
            logger.LogInformation("Generated JWT signing key at {Path}", path);
        }

        _keyId = Convert.ToHexString(SHA256.HashData(_signingKey.ExportSubjectPublicKeyInfo()))[..16].ToLowerInvariant();
    }

    /// <summary>Same claims as Meadow.Cloud's SecurityHelper.CreateJwt.</summary>
    public string CreateJwt(DeviceRecord device)
    {
        var now = DateTimeOffset.UtcNow;
        var header = new Dictionary<string, object> { ["alg"] = "RS256", ["typ"] = "JWT", ["kid"] = _keyId };
        var payload = new Dictionary<string, object>
        {
            ["sub"] = device.Id,
            ["oid"] = device.OrgId,
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.AddMinutes(_options.TokenLifetimeMinutes).ToUnixTimeSeconds(),
            ["iat"] = now.ToUnixTimeSeconds(),
            ["iss"] = _options.TokenIssuer,
            ["aud"] = _options.TokenAudience,
            ["mqtt-acl"] = new { sub = new[] { $"{device.OrgId}/#" }, pub = new[] { $"{device.OrgId}/#" } },
        };

        var signingInput = $"{B64Url(JsonSerializer.SerializeToUtf8Bytes(header))}.{B64Url(JsonSerializer.SerializeToUtf8Bytes(payload))}";
        var signature = _signingKey.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{signingInput}.{B64Url(signature)}";
    }

    /// <summary>
    /// Meadow.Cloud's DeviceLogin: a fresh AES key encrypts the JWT (AES-CBC, PKCS7, UTF-8);
    /// the AES key is RSA-encrypted (PKCS#1 v1.5) to the device's public key. Only the device's
    /// private key -- in F7 hardware, or ~/.ssh/id_rsa on desktop -- can recover the token.
    /// </summary>
    public DeviceLoginResponse CreateLoginResponse(DeviceRecord device, string jwt)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(device.PublicKey);

        using var aes = Aes.Create();
        aes.KeySize = 256;
        aes.GenerateKey();
        aes.GenerateIV();
        var cipherText = aes.EncryptCbc(Encoding.UTF8.GetBytes(jwt), aes.IV, PaddingMode.PKCS7);

        return new DeviceLoginResponse(
            Convert.ToBase64String(rsa.Encrypt(aes.Key, RSAEncryptionPadding.Pkcs1)),
            Convert.ToBase64String(cipherText),
            Convert.ToBase64String(aes.IV));
    }

    /// <summary>Validates signature, lifetime, issuer and audience. Returns null if invalid.</summary>
    public DeviceClaims? Validate(string? jwt, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(jwt)) { error = "missing token"; return null; }

        var parts = jwt.Split('.');
        if (parts.Length != 3) { error = "malformed token"; return null; }

        try
        {
            var signature = FromB64Url(parts[2]);
            if (!_signingKey.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), signature,
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            {
                error = "invalid signature";
                return null;
            }

            using var doc = JsonDocument.Parse(FromB64Url(parts[1]));
            var root = doc.RootElement;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var skew = 60;

            var exp = root.GetProperty("exp").GetInt64();
            if (now > exp + skew) { error = "token expired"; return null; }
            if (root.TryGetProperty("nbf", out var nbf) && now + skew < nbf.GetInt64()) { error = "token not yet valid"; return null; }
            if (root.GetProperty("iss").GetString() != _options.TokenIssuer) { error = "wrong issuer"; return null; }
            if (root.GetProperty("aud").GetString() != _options.TokenAudience) { error = "wrong audience"; return null; }

            return new DeviceClaims(
                root.GetProperty("sub").GetString()!,
                root.GetProperty("oid").GetString()!,
                DateTimeOffset.FromUnixTimeSeconds(exp));
        }
        catch (Exception ex) when (ex is FormatException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            error = "malformed token";
            return null;
        }
    }

    /// <summary>Public half of the signing key, so tests can verify tokens independently.</summary>
    public object Jwks()
    {
        var p = _signingKey.ExportParameters(false);
        return new
        {
            keys = new[]
            {
                new { kty = "RSA", use = "sig", alg = "RS256", kid = _keyId, n = B64Url(p.Modulus!), e = B64Url(p.Exponent!) }
            }
        };
    }

    private static string B64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromB64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
