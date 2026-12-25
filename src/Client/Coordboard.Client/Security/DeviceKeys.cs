using System.Security.Cryptography;
using System.Text.Json;

namespace Coordboard.Client.Security;

/// <summary>The device's ECDSA P-256 key. The private key (PKCS#8) lives only in the credential store.</summary>
public sealed class DeviceKeys(ICredentialVault store)
{
    public static ECDsa Generate() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public async Task<ECDsa?> LoadAsync(CredentialName credentialKey, CancellationToken ct = default)
    {
        var pkcs8 = await store.GetAsync(credentialKey, ct);
        if (pkcs8 is null)
        {
            return null;
        }

        var key = ECDsa.Create();
        try
        {
            key.ImportPkcs8PrivateKey(pkcs8, out _);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }

        return key;
    }

    public async Task SaveAsync(CredentialName credentialKey, ECDsa key, CancellationToken ct = default)
    {
        var pkcs8 = key.ExportPkcs8PrivateKey();
        try
        {
            await store.SetAsync(credentialKey, pkcs8, ct);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }
    }

    public Task<bool> DeleteAsync(CredentialName credentialKey, CancellationToken ct = default) => store.DeleteAsync(credentialKey, ct);

    /// <summary>SPKI (SubjectPublicKeyInfo) DER, base64 — what the server stores.</summary>
    public static string PublicKeySpki(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    /// <summary>Lower-case hex SHA-256 of the SPKI bytes (the fingerprint people compare on both screens).</summary>
    public static string Fingerprint(ECDsa key) => Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
}

/// <summary>Compact JWS with ES256 (r||s signature, as JOSE requires).</summary>
public static class Jws
{
    public static string SignEs256(ECDsa key, IReadOnlyDictionary<string, object?> payload)
    {
        var header = Base64Url.Encode(JsonSerializer.Serialize(new Dictionary<string, object> { ["alg"] = "ES256", ["typ"] = "JWT" }));
        var body = Base64Url.Encode(JsonSerializer.Serialize(payload));
        var signingInput = $"{header}.{body}";
        var sig = key.SignData(System.Text.Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{signingInput}.{Base64Url.Encode(sig)}";
    }

    public static bool VerifyEs256(string jws, ECDsa publicKey, out JsonElement payload)
    {
        payload = default;
        var parts = jws.Split('.');
        if (parts.Length != 3)
        {
            return false;
        }

        var ok = publicKey.VerifyData(
            System.Text.Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"),
            Base64Url.Decode(parts[2]),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        if (ok)
        {
            payload = JsonDocument.Parse(Base64Url.Decode(parts[1])).RootElement.Clone();
        }

        return ok;
    }

    /// <summary>Reads a JWT's payload without validating it (only to show expiry/claims locally).</summary>
    public static JsonElement? ReadPayload(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2)
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(Base64Url.Decode(parts[1])).RootElement.Clone();
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The device assertion of CLIENT-API §3: iss=sub=deviceId, aud=token endpoint, exp = iat + 60 s, fresh jti.</summary>
    public static string DeviceAssertion(ECDsa key, Guid deviceId, Uri server, DateTimeOffset now)
    {
        var iat = now.ToUnixTimeSeconds();
        return SignEs256(key, new Dictionary<string, object?>
        {
            ["iss"] = deviceId.ToString(),
            ["sub"] = deviceId.ToString(),
            ["aud"] = $"{server.GetLeftPart(UriPartial.Authority)}/api/v1/coord/devices/token",
            ["iat"] = iat,
            ["exp"] = iat + 60,
            ["jti"] = Guid.CreateVersion7().ToString(),
        });
    }

    /// <summary>The rotation proof of CLIENT-API §4, signed with the NEW key.</summary>
    public static string RotationProof(ECDsa newKey, Guid deviceId, DateTimeOffset now) =>
        SignEs256(newKey, new Dictionary<string, object?>
        {
            ["deviceId"] = deviceId.ToString(),
            ["iat"] = now.ToUnixTimeSeconds(),
            ["jti"] = Guid.CreateVersion7().ToString(),
        });
}
