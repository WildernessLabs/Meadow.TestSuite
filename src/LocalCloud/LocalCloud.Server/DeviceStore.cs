using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace LocalCloud.Server;

/// <summary>A provisioned device, persisted as {DataDirectory}/devices/{ID}.json.</summary>
public record DeviceRecord
{
    public required string Id { get; init; }
    public required string OrgId { get; init; }
    public string? CollectionId { get; init; }
    public string Name { get; init; } = "";
    public required string PublicKey { get; init; }
    public required DateTimeOffset CreatedOn { get; init; }
    public DateTimeOffset? LastLoginOn { get; init; }
}

/// <summary>Body of POST /api/devices; same fields Meadow.Cloud's AddDeviceMessage / the Meadow CLI send.</summary>
public record AddDeviceRequest(string Id, string? OrgId, string? CollectionId, string? Name, string PublicKey);

/// <summary>Body of POST /api/devices/{id}; same fields as Meadow.Cloud's UpdateDeviceMessage.</summary>
public record UpdateDeviceRequest(string? Name, string? PublicKey);

public class DeviceProvisioningException(string message) : Exception(message);

/// <summary>
/// Device registry: device ID -> org + RSA public key, the only thing Meadow.Cloud keeps
/// for device authentication. Private keys never leave the device.
/// </summary>
public partial class DeviceStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _directory;
    private readonly string _defaultOrgId;
    private readonly object _lock = new();

    public DeviceStore(IOptions<LocalCloudOptions> options)
    {
        _directory = Path.Combine(options.Value.DataDirectory, "devices");
        _defaultOrgId = options.Value.DefaultOrgId;
        Directory.CreateDirectory(_directory);
    }

    public DeviceRecord Add(AddDeviceRequest request)
    {
        var id = NormalizeId(request.Id);
        var publicKey = NormalizePublicKey(request.PublicKey);
        var orgId = string.IsNullOrWhiteSpace(request.OrgId) ? _defaultOrgId : request.OrgId.Trim();
        ValidateOrgId(orgId);

        lock (_lock)
        {
            var existing = Get(id);
            if (existing != null && existing.OrgId != orgId)
            {
                // Meadow.Cloud: "This device is already registered with a different org"
                throw new DeviceProvisioningException($"Device {id} is already registered with org '{existing.OrgId}'");
            }

            var record = (existing ?? new DeviceRecord { Id = id, OrgId = orgId, PublicKey = publicKey, CreatedOn = DateTimeOffset.UtcNow }) with
            {
                CollectionId = request.CollectionId ?? existing?.CollectionId,
                Name = string.IsNullOrWhiteSpace(request.Name) ? existing?.Name ?? "" : request.Name,
                PublicKey = publicKey,
            };
            Save(record);
            return record;
        }
    }

    public DeviceRecord? Update(string id, UpdateDeviceRequest request)
    {
        lock (_lock)
        {
            var existing = Get(id);
            if (existing == null) return null;
            var record = existing with
            {
                Name = request.Name ?? existing.Name,
                PublicKey = request.PublicKey == null ? existing.PublicKey : NormalizePublicKey(request.PublicKey),
            };
            Save(record);
            return record;
        }
    }

    public DeviceRecord? Get(string id)
    {
        var path = PathFor(NormalizeId(id));
        return File.Exists(path) ? JsonSerializer.Deserialize<DeviceRecord>(File.ReadAllText(path)) : null;
    }

    public IReadOnlyList<DeviceRecord> List() =>
        Directory.EnumerateFiles(_directory, "*.json")
            .Select(p => JsonSerializer.Deserialize<DeviceRecord>(File.ReadAllText(p))!)
            .OrderBy(d => d.Id)
            .ToList();

    public bool Delete(string id)
    {
        var path = PathFor(NormalizeId(id));
        lock (_lock)
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
    }

    public DeviceRecord MarkLogin(DeviceRecord device)
    {
        lock (_lock)
        {
            var updated = device with { LastLoginOn = DateTimeOffset.UtcNow };
            Save(updated);
            return updated;
        }
    }

    /// <summary>Core and the CLI uppercase device IDs; do the same so lookups match.</summary>
    public static string NormalizeId(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new DeviceProvisioningException("Device id is required");
        var clean = id.Trim().ToUpperInvariant();
        if (!SafeId().IsMatch(clean)) throw new DeviceProvisioningException($"Invalid device id '{id}'");
        return clean;
    }

    /// <summary>
    /// Accepts the formats Meadow devices report: F7 "BEGIN PUBLIC KEY" (SPKI) and desktop
    /// "BEGIN RSA PUBLIC KEY" (PKCS#1), including the single-line form that
    /// `meadow device provision --gen-command` prints. Returns a well-formed PEM.
    /// </summary>
    public static string NormalizePublicKey(string publicKey)
    {
        if (string.IsNullOrWhiteSpace(publicKey)) throw new DeviceProvisioningException("publicKey is required");

        var match = PemBlock().Match(publicKey);
        if (!match.Success)
            throw new DeviceProvisioningException("publicKey must be a PEM 'PUBLIC KEY' or 'RSA PUBLIC KEY'");

        var label = match.Groups["label"].Value;
        var body = Regex.Replace(match.Groups["body"].Value, @"\s+", "");
        var lines = Enumerable.Range(0, (body.Length + 63) / 64)
            .Select(i => body.Substring(i * 64, Math.Min(64, body.Length - i * 64)));
        var pem = $"-----BEGIN {label}-----\n{string.Join("\n", lines)}\n-----END {label}-----\n";

        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(pem);
            if (rsa.KeySize < 1024) throw new DeviceProvisioningException($"RSA key is too small ({rsa.KeySize} bits)");
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw new DeviceProvisioningException($"publicKey is not a valid RSA public key: {ex.Message}");
        }
        return pem;
    }

    private static void ValidateOrgId(string orgId)
    {
        // Used in MQTT topics, so no wildcards or separators.
        if (orgId.IndexOfAny(new[] { '/', '+', '#' }) >= 0 || orgId.Length > 128)
            throw new DeviceProvisioningException($"Invalid orgId '{orgId}'");
    }

    private void Save(DeviceRecord record) => File.WriteAllText(PathFor(record.Id), JsonSerializer.Serialize(record, Json));

    private string PathFor(string id) => Path.Combine(_directory, $"{id}.json");

    [GeneratedRegex("^[A-Z0-9_-]{1,64}$")]
    private static partial Regex SafeId();

    [GeneratedRegex(@"-----BEGIN (?<label>(RSA )?PUBLIC KEY)-----(?<body>[A-Za-z0-9+/=\s]+)-----END \k<label>-----")]
    private static partial Regex PemBlock();
}
